using GameServer.API.Client;
using GameServer.API.Client.Extensions;
using GameServer.API.Client.Interfaces;
using GameServer.API.Client.Services;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;

namespace GameServer.API.Client.Tests;

public sealed class AgentRegistrationClientTests
{
    [Fact]
    public void AddGameServerApiClients_RegistersAllRestClients()
    {
        var services = new ServiceCollection();
        services.AddGameServerApiClients("http://localhost:5164");

        using var provider = services.BuildServiceProvider();

        Assert.NotNull(provider.GetRequiredService<IGameServersApi>());
        Assert.NotNull(provider.GetRequiredService<IGameTypesApi>());
        Assert.NotNull(provider.GetRequiredService<IPortApi>());
        Assert.NotNull(provider.GetRequiredService<IAgentPortsApi>());
        Assert.NotNull(provider.GetRequiredService<IAgentsApi>());
        Assert.NotNull(provider.GetRequiredService<IGameTypeAssetsApi>());
    }

    [Fact]
    public async Task AddAgentRegistrationClient_RegistersSingletonClient()
    {
        var services = new ServiceCollection();
        services.AddAgentRegistrationClient("http://localhost:5164/hubs/agentregistration", [2, 5, 10]);

        await using var provider = services.BuildServiceProvider();

        var client1 = provider.GetRequiredService<IAgentRegistrationClient>();
        var client2 = provider.GetRequiredService<IAgentRegistrationClient>();

        Assert.Same(client1, client2);
        Assert.False(client1.IsConnected);
        Assert.Equal(HubConnectionState.Disconnected, client1.State);
    }

    [Fact]
    public void Constructor_WithEmptyHubUrl_ThrowsArgumentException()
    {
        Assert.Throws<ArgumentException>(() => new AgentRegistrationClient(" "));
    }

    [Fact]
    public async Task OnPrimaryServiceShuttingDown_ReturnsDisposableSubscription()
    {
        await using var client = new AgentRegistrationClient("http://localhost:5164/hubs/agentregistration");
        using var subscription = client.OnPrimaryServiceShuttingDown(_ => Task.CompletedTask);

        Assert.NotNull(subscription);
    }

    [Fact]
    public async Task UpdateManagedContainersAsync_WithNullSnapshot_ThrowsArgumentNullException()
    {
        await using var client = new AgentRegistrationClient("http://localhost:5164/hubs/agentregistration");

        await Assert.ThrowsAsync<ArgumentNullException>(() => client.UpdateManagedContainersAsync(null!));
    }
}
