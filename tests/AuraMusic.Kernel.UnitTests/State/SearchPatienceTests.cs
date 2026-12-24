namespace AuraMusic.Kernel.UnitTests.State;

public sealed class SearchPatienceTests
{
    readonly Mock<TimeProvider> time = new() { CallBase = true };
    TimeSpan now;

    public SearchPatienceTests()
    {
        time.Setup(clock => clock.TimestampFrequency).Returns(TimeSpan.TicksPerSecond);
        time.Setup(clock => clock.GetTimestamp()).Returns(() => now.Ticks);
    }

    [Fact]
    public void HasRunOut_OnlyAfterTheWholeLimit()
    {
        var patience = new SearchPatience(time.Object);

        patience.HasRunOut(new Searching()).ShouldBeFalse();
        now = SearchPatience.Limit - TimeSpan.FromSeconds(1);
        patience.HasRunOut(new Searching("Bluetooth off")).ShouldBeFalse();
        now = SearchPatience.Limit;
        patience.HasRunOut(new Searching()).ShouldBeTrue();
    }

    [Fact]
    public void HasRunOut_CountsAgain_OnceAPhoneWasFound()
    {
        var patience = new SearchPatience(time.Object);
        _ = patience.HasRunOut(new Searching());

        now = TimeSpan.FromMinutes(9);
        patience.HasRunOut(new Listening("Nord 2", Links.Wifi)).ShouldBeFalse();
        now = TimeSpan.FromMinutes(60);
        patience.HasRunOut(new Listening("Nord 2", Links.Wifi)).ShouldBeFalse();
        patience.HasRunOut(new Searching()).ShouldBeFalse();
        now = TimeSpan.FromMinutes(69);
        patience.HasRunOut(new Searching()).ShouldBeFalse();
        now = TimeSpan.FromMinutes(70);
        patience.HasRunOut(new Searching()).ShouldBeTrue();
    }
}
