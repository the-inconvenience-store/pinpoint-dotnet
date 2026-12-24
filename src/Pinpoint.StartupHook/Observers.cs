using System.Diagnostics;
using Pinpoint.Runtime;

namespace Pinpoint.StartupHook;

/// <summary>Starts the recorder and subscribes to the framework's diagnostic sources as they appear.</summary>
sealed class Observers(Config config) : IObserver<DiagnosticListener>
{
    public static void Start()
    {
        try
        {
            var config = Config.Read();
            if (!config.Enabled) return;
            Tracer.Start(config);
            DiagnosticListener.AllListeners.Subscribe(new Observers(config));
            ActivityObserver.Listen();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException)
        {
            Console.Error.WriteLine($"pinpoint: not recording: {error.Message}");
        }
    }

    public void OnNext(DiagnosticListener value)
    {
        EventObserver? observer = value.Name switch
        {
            "Microsoft.AspNetCore" => new InboundObserver(),
            "Microsoft.Extensions.Hosting" => new HostObserver(),
            "HttpHandlerDiagnosticListener" => new HttpClientObserver(config.Bodies),
            "SqlClientDiagnosticListener" => new SqlObserver(),
            _ => null,
        };
        if (observer is not null) value.Subscribe(observer, observer.IsEnabled);
    }

    public void OnCompleted() { }

    public void OnError(Exception error) { }
}
