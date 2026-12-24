using Xunit;

namespace Pinpoint.Tests;

/// <summary>A process has one recorder, which writes to one file, so every test class shares the fixtures.</summary>
[CollectionDefinition(Name)]
public sealed class SharedRecorder : ICollectionFixture<WovenFixtures>
{
    internal const string Name = "recorder";
}
