namespace NexoraRent.IntegrationTests;

/// <summary>
/// Tests that count the cars (the public list, the dashboard, the reservation calendar), and the
/// admin car tests that add cars.
/// They run one after another so a car being added is never counted.
/// </summary>
[CollectionDefinition(Name)]
public sealed class FleetTests
{
    public const string Name = "Fleet";
}
