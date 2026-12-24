using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Pinpoint.Runtime;

namespace Pinpoint.StartupHook;

/// <summary>A host that has just been built has the app's settings, from files and vaults too, and so its secrets.</summary>
sealed class HostObserver : EventObserver
{
    const string Built = "HostBuilt";

    public override bool IsEnabled(string name) => name is Built;

    protected override void On(string name, object payload)
    {
        if (name is Built && payload is IHost host && host.Services.GetService(typeof(IConfiguration)) is IConfiguration settings) KnownSecrets.Add(settings.AsEnumerable());
    }
}
