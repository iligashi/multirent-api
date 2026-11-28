namespace NexoraRent.IntegrationTests;

/// <summary>
/// Tests that count the available cars, and the admin car tests that add cars for a moment.
/// They run one after another so a car being added is never counted.
/// </summary>
[CollectionDefinition(Name)]
public sealed class FleetTests
{
    public const string Name = "Fleet";
}
