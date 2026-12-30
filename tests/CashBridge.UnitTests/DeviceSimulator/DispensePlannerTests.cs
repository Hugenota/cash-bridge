using CashBridge.Simulators.Device.Cash;

namespace CashBridge.UnitTests.DeviceSimulator;

public sealed class DispensePlannerTests
{
    private static readonly Notes Full = Of((50_000, 20), (20_000, 100), (10_000, 100), (5_000, 100), (2_000, 100));

    [Theory]
    [InlineData(50_000, "50000x1")]
    [InlineData(38_000, "20000x1 10000x1 2000x4")]
    [InlineData(6_000, "2000x3")]
    [InlineData(13_000, "5000x1 2000x4")]
    public void PossibleAmount_planned_usesFewestNotes(long amount, string notes) =>
        new DispensePlanner(Full, 40).Plan(amount)!.ToString().ShouldBe(notes);

    [Fact]
    public void LargestNoteFirst_wouldFail_anotherSetIsFound() =>
        new DispensePlanner(Of((5_000, 1), (2_000, 3)), 40).Plan(6_000)!.ToString().ShouldBe("2000x3");

    [Theory]
    [InlineData(0)]
    [InlineData(-5_000)]
    [InlineData(1_000)]
    [InlineData(3_000)]
    [InlineData(5_001)]
    [InlineData(long.MaxValue)]
    public void ImpossibleAmount_planned_givesNothing(long amount) =>
        new DispensePlanner(Full, 40).Plan(amount).ShouldBeNull();

    [Fact]
    public void Plan_never_usesMoreNotesThanTheCassettesHave()
    {
        var planner = new DispensePlanner(Of((10_000, 2), (5_000, 1)), 40);

        planner.Plan(25_000)!.ToString().ShouldBe("10000x2 5000x1");
        planner.Plan(30_000).ShouldBeNull();
    }

    [Fact]
    public void Plan_never_exceedsWhatFitsInTheSlot()
    {
        var planner = new DispensePlanner(Of((2_000, 100)), 40);

        planner.Plan(80_000)!.Total.ShouldBe(80_000);
        planner.Plan(82_000).ShouldBeNull();
        planner.Max.ShouldBe(80_000);
    }

    [Theory]
    [InlineData(3_000, 2_000L, 4_000L)]
    [InlineData(1_000, null, 2_000L)]
    [InlineData(5_100, 5_000L, 6_000L)]
    [InlineData(99_900_000, 2_000_000L - 0, null)]
    public void ImpossibleAmount_checked_hasNearestPossibleOnes(long amount, long? lower, long? higher)
    {
        var planner = new DispensePlanner(Of((50_000, 40), (5_000, 10), (2_000, 10)), 40);

        planner.NearestBelow(amount).ShouldBe(lower);
        planner.NearestAbove(amount).ShouldBe(higher);
    }

    [Fact]
    public void EmptyCassettes_planned_giveNothing()
    {
        var planner = new DispensePlanner(Of((10_000, 0)), 40);

        planner.Plan(10_000).ShouldBeNull();
        planner.Max.ShouldBe(0);
        planner.NearestAbove(1).ShouldBeNull();
    }

    private static Notes Of(params (long Denomination, int Count)[] notes) =>
        new(notes.ToDictionary(note => note.Denomination, note => note.Count));
}
