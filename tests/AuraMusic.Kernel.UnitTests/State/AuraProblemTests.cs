namespace AuraMusic.Kernel.UnitTests.State;

public sealed class AuraProblemTests
{
    [Fact]
    public void ReasonOf_KeepsTheWordsOfTheApp()
    {
        AuraProblem.ReasonOf(new AuraProblem("Turn Bluetooth on"), "Start again").ShouldBe("Turn Bluetooth on");
        AuraProblem.ReasonOf(new InvalidDataException("Another version"), "Start again").ShouldBe("Another version");
    }

    [Fact]
    public void ReasonOf_NeverShowsATechnicalMessage()
    {
        AuraProblem.ReasonOf(new InvalidOperationException("startRecording() called on an uninitialized AudioRecord."), "Start again").ShouldBe("Start again");
        AuraProblem.ReasonOf(new IOException("read failed, socket might closed"), "Start again").ShouldBe("Start again");
    }
}
