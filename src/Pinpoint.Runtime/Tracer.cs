using System.Collections;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Pinpoint.Runtime;

/// <summary>
/// What woven code calls. Nothing is recorded until the startup hook calls <see cref="Start"/>, so a
/// woven assembly run without the hook behaves as it did before.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class Tracer
{
    /// <summary>The method creates delegates: work it hands to other threads should be recorded under it.</summary>
    public const int FlagScope = 1;
    /// <summary>A test method: never gathered into the startup trace.</summary>
    public const int FlagTest = 2;

    /// <summary>Whether calls are being recorded. Woven code looks here before it gathers anything to report.</summary>
    [SuppressMessage("Design", "MA0069:Non-constant static fields should not be visible", Justification = "Read in every woven call: a field is the cheapest there is.")]
    [SuppressMessage("Usage", "CA2211:Non-constant fields should not be visible", Justification = "Read in every woven call: a field is the cheapest there is.")]
    [SuppressMessage("Critical Code Smell", "S2223:Non-constant static fields should not be visible", Justification = "Read in every woven call: a field is the cheapest there is.")]
    [SuppressMessage("Minor Code Smell", "S1104:Fields should not have public accessibility", Justification = "Read in every woven call: a field is the cheapest there is.")]
    public static bool On;
    /// <summary>The arguments of a method that takes none.</summary>
    public static readonly object?[] NoArguments = [];

    internal static Recorder? Active { get; private set; }
    static readonly object StartLock = new();
    static readonly List<Site> Sites = [new("", 0, "startup"), new("", 0, "request")];
    static readonly TraceStats Stats = new();
    static readonly ConcurrentDictionary<string, RefStruct> RefStructs = new(StringComparer.Ordinal);

    internal static void Start(Config config)
    {
        lock (StartLock)
        {
            if (Active is not null || !config.Enabled) return;
            KnownSecrets.Add(Variables());
            Active = new Recorder(config, Sites, Stats);
            On = true;
        }
    }

    static IEnumerable<KeyValuePair<string, string?>> Variables()
    {
        foreach (DictionaryEntry variable in Environment.GetEnvironmentVariables()) yield return KeyValuePair.Create((string)variable.Key, (string?)variable.Value);
    }

    /// <summary>
    /// Adds one woven assembly's methods to the site table and returns the index of the first.
    /// The table is text: <c>S kind count</c> and <c>U count</c> for what was left out, <c>F path</c>
    /// for a file, then <c>line name</c> for each method in it.
    /// </summary>
    public static int Register(string table)
    {
        ArgumentNullException.ThrowIfNull(table);
        lock (Sites)
        {
            var first = Sites.Count;
            var file = "";
            foreach (var line in table.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var space = line.IndexOf(' ', StringComparison.Ordinal);
                var rest = line[(space + 1)..];
                if (line[0] == 'F')
                {
                    file = rest;
                    Stats.Files++;
                }
                else if (line[0] == 'U') Stats.Unmapped += int.Parse(rest, CultureInfo.InvariantCulture);
                else if (line[0] == 'S')
                {
                    var split = rest.IndexOf(' ', StringComparison.Ordinal);
                    var kind = rest[..split];
                    Stats.Skipped[kind] = Stats.Skipped.GetValueOrDefault(kind) + int.Parse(rest.AsSpan(split + 1), CultureInfo.InvariantCulture);
                }
                else Sites.Add(new(file, int.Parse(line.AsSpan(0, space), CultureInfo.InvariantCulture), rest));
            }
            Stats.Wrapped += Sites.Count - first;
            return first;
        }
    }

    /// <summary>A method was entered.</summary>
    public static void Enter(int site, object?[] args, int flags, out Frame frame)
    {
        frame = default;
        Active?.Enter(site, args, flags, ref frame);
    }

    /// <summary>The method is returning <paramref name="value"/>.</summary>
    public static void Return(object? value, ref Frame frame)
    {
        if (frame.Trace is not null) Recorder.SetValue(ref frame, value);
    }

    /// <summary>
    /// An exception is passing through the method. Called from an exception filter, before anything is
    /// unwound, and always declines, so the app's own handlers and stack traces are unaffected.
    /// </summary>
    public static int Threw(object error, ref Frame frame)
    {
        if (frame.Trace is not null) Recorder.SetError(ref frame, error);
        return 0;
    }

    /// <summary>The method has been left, by returning or throwing.</summary>
    public static void Exit(ref Frame frame)
    {
        if (frame.Trace is not null) Active!.Exit(ref frame);
    }

    /// <summary>An async method was called. The result is kept in its state machine.</summary>
    public static object? EnterAsync(int site, object?[] args, int flags) => Active?.EnterAsync(site, args, flags);

    /// <summary>The async method's body starts, or carries on after an await, on this thread.</summary>
    public static void Resume(object? call, out Frame frame)
    {
        frame = default;
        if (call is Scope scope) Recorder.Resume(scope, ref frame);
    }

    /// <summary>The async method's body leaves this thread: at an await, or for good.</summary>
    public static void Suspend(ref Frame frame)
    {
        if (frame.Trace is not null) Recorder.Suspend(ref frame);
    }

    /// <summary>The async method completes with <paramref name="value"/>.</summary>
    public static void AsyncReturn(object? value, object? call)
    {
        if (call is Scope scope) Active!.AsyncDone(scope, value, threw: false);
    }

    /// <summary>The async method completes and returns nothing.</summary>
    public static void AsyncDone(object? call)
    {
        if (call is Scope scope) Active!.AsyncDone(scope, Undefined.Value, threw: false);
    }

    /// <summary>The async method completes with an exception.</summary>
    public static void AsyncThrew(object error, object? call)
    {
        if (call is Scope scope) Active!.AsyncDone(scope, error, threw: true);
    }

    /// <summary>An iterator was called. Nothing in it has run yet; the result is kept in its state machine.</summary>
    public static object? Iterator(int site, object?[] args) => new Iteration(site, args);

    /// <summary>An iterator is asked for an enumerator. One whose last pass is over serves again as it is.</summary>
    public static object? Afresh(object? pass) => pass is Iteration { Over: true } ? Again(pass) : pass;

    /// <summary>The same iterator is gone through once more, or by another thread.</summary>
    public static object? Again(object? pass) => pass is Iteration before ? new Iteration(before.Site, before.Args) : null;

    /// <summary>An iterator's body starts, or carries on, to find the next item.</summary>
    public static void Step(object? pass, out Frame frame)
    {
        frame = default;
        if (pass is Iteration iteration) Active!.Step(iteration, ref frame);
    }

    /// <summary>The body has found an item, or that there are no <paramref name="more"/>.</summary>
    public static void Stepped(bool more, object? pass)
    {
        if (pass is not Iteration { Call: not null, Over: false } iteration) return;
        if (more) iteration.Items++;
        else Active!.End(iteration, new RefStruct(iteration.Items == 1 ? "1 item" : $"{iteration.Items} items"), threw: false);
    }

    /// <summary>The body threw. Called from an exception filter in some places, and always declines.</summary>
    public static int StepThrew(object error, object? pass)
    {
        if (pass is Iteration { Call: not null, Over: false } iteration) Active!.End(iteration, error, threw: true);
        return 0;
    }

    /// <summary>The iterator is disposed of, perhaps before its last item.</summary>
    public static void Abandon(object? pass) => Stepped(more: false, pass);

    /// <summary>A method that sends something is about to be called. The result stands for the call in the two methods below.</summary>
    public static object? Calling(object? target, string method, object?[] args)
    {
        Edge? edge = null;
        if (Active is { } recorder && target is not null) Output.Try(() => edge = OutgoingCall.Begin(recorder, target, method, args));
        return edge;
    }

    /// <summary>The method returned <paramref name="result"/>, which may be a task still running.</summary>
    public static void Called(object? result, object? call)
    {
        if (call is Edge edge) Output.Try(() => OutgoingCall.End(edge, result));
    }

    /// <summary>The method threw. Called from an exception filter, and always declines.</summary>
    public static int CallThrew(object error, object? call)
    {
        if (call is Edge edge) OutgoingCall.Fail(edge, error as Exception);
        return 0;
    }

    /// <summary>Stands in for a value that cannot be boxed (a Span, a pointer) or has none yet (an out parameter).</summary>
    public static object Unboxable(string type) => RefStructs.GetOrAdd(type, static t => new RefStruct(t));
}
