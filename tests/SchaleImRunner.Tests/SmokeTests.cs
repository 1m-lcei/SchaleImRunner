namespace SchaleImRunner.Tests;

public class SmokeTests
{
    [Test]
    public async Task ApplicationHasEntryPoint()
    {
        await Assert.That(System.Reflection.Assembly.Load("SchaleImRunner").EntryPoint).IsNotNull();
    }
}
