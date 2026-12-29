using System.Net;
using Azure;
using Azure.ResourceManager.Resources;

namespace LabManager.Azure.Tests;

/// <summary>The session contract, and the fake other tests rely on to stand in for Azure.</summary>
public class AzureSessionTests
{
    [Fact]
    public void WithoutASignIn_ThereIsNoClient_AndTheMessageSaysWhy()
    {
        var expired = AzureSessionInfo.SignedOut with { State = AzureSessionState.Expired, Detail = "The last sign-in has expired." };

        var fromFake = Assert.Throws<AzureNotSignedInException>(() => new FakeAzureSession(expired).GetArmClient());
        Assert.Equal("Sign in to Azure first. The last sign-in has expired.", fromFake.Message);

        Assert.Throws<AzureNotSignedInException>(() => new SignedOutAzureSession().GetArmClient());
    }

    [Fact]
    public async Task ASessionRestoredInAJob_RaisesChangedOnce_AndThenHasAClient()
    {
        var session = new FakeAzureSession(AzureSessionInfo.SignedOut) { Restorable = FakeAzureSession.SignedInInfo };
        var raised = 0;
        session.Changed += (_, _) => raised++;

        Assert.True(await session.TryRestoreAsync());
        Assert.True(await session.TryRestoreAsync());

        Assert.Equal(1, raised);
        Assert.NotNull(session.GetArmClient());
        Assert.False(await new SignedOutAzureSession().TryRestoreAsync());
    }

    /// <summary>The real SDK client, end to end over the fake transport.</summary>
    [Fact]
    public async Task TheFakesClient_ReadsAResourceThroughTheRealSdk_WithoutTheNetwork()
    {
        var session = new FakeAzureSession();
        var group = $"/subscriptions/{FakeAzureSession.SubscriptionId}/resourceGroups/rg-lab1";
        session.Responses.On(HttpMethod.Get, group,
            $$$"""{"id":"{{{group}}}","name":"rg-lab1","type":"Microsoft.Resources/resourceGroups","location":"westeurope","properties":{"provisioningState":"Succeeded"}}""");

        var client = session.GetArmClient();
        ResourceGroupResource read = await client.GetResourceGroupResource(new(group)).GetAsync();

        Assert.Equal("westeurope", read.Data.Location.Name);

        var missing = await Assert.ThrowsAsync<RequestFailedException>(
            () => client.GetResourceGroupResource(new(group.Replace("lab1", "lab2"))).GetAsync());
        Assert.Equal((int)HttpStatusCode.NotFound, missing.Status);
        Assert.Equal("ResourceNotFound", missing.ErrorCode);
        Assert.Equal([$"GET {group}", $"GET {group.Replace("lab1", "lab2")}"], session.Responses.Requests,
            StringComparer.OrdinalIgnoreCase);
    }
}
