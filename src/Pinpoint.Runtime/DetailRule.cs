namespace Pinpoint.Runtime;

/// <summary>A request, written by <c>pinpoint detail</c>, for more (or less) detail on the next matching traces.</summary>
sealed record DetailRule(string? Fn, bool Full, double? MinMs);
