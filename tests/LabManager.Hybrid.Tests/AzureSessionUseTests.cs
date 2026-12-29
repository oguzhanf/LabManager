using LabManager.Azure;
using LabManager.Azure.Tests;

namespace LabManager.Hybrid.Tests;

/// <summary>This project gets Azure through the session contract only, and tests get it from the shared fake.</summary>
public class AzureSessionUseTests
{
    [Fact]
    public void ASignOut_TakesTheClientAway()
    {
        var session = new FakeAzureSession();
        Assert.NotNull(session.GetArmClient());

        session.Set(AzureSessionInfo.SignedOut);

        Assert.Throws<AzureNotSignedInException>(() => session.GetArmClient());
    }
}