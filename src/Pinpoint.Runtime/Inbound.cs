namespace Pinpoint.Runtime;

/// <summary>What an incoming request asked for.</summary>
sealed record Inbound(string Method, string Url);
