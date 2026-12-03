using GameServerControl.Agent.Servers;
using GameServerControl.Shared;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace GameServerControl.Agent.IntegrationTests;

public sealed class InstallReservationTests
{
    [Fact]
    public void Reservation_blocks_competing_registration_edit_and_install_until_released()
    {
        using var factory = new AgentTestFactory();
        using var client = factory.CreateClientWithToken(AgentTestFactory.AdminToken);
        var registry = factory.Services.GetRequiredService<ServerRegistry>();
        var store = factory.Services.GetRequiredService<ServerStore>();
        var root = Path.Combine(factory.TempRoot, "gamma-game");
        var def = registry.Get("alpha")! with
        {
            Id = "gamma", Name = "Gamma", GuestWorkingDir = root,
            GuestExePath = Path.Combine(root, "server.bin"),
            NetworkPorts = [], DiscordWebhookUrl = null
        };
        var child = def with
        {
            Id = "delta", GuestWorkingDir = Path.Combine(root, "child"),
            GuestExePath = Path.Combine(root, "child", "server.bin")
        };

        using (var reservation = store.ReserveInstallation(def, root))
        {
            Assert.Throws<InvalidOperationException>(() => store.Add(def));
            Assert.Throws<InvalidOperationException>(() => store.ReserveInstallation(def, root));
            Assert.Throws<InvalidOperationException>(() => store.ReserveInstallation(child, child.GuestWorkingDir));
            Assert.Throws<InvalidOperationException>(() => store.Add(child));
            Assert.Throws<InvalidOperationException>(() => store.Update("beta",
                child with { Id = "beta" }, preserveNotifications: true));
            store.ValidateNewInstallation(def, root, reservation);
            Assert.Equal("gamma", reservation.Register(def).Id);
        }

        Assert.NotNull(registry.Get("gamma"));
        var next = def with { Id = "epsilon", GuestWorkingDir = root + "-next", GuestExePath = Path.Combine(root + "-next", "server.bin") };
        using (store.ReserveInstallation(next, next.GuestWorkingDir)) { }
        using var afterCancellation = store.ReserveInstallation(next, next.GuestWorkingDir);
        Assert.Equal("epsilon", afterCancellation.Register(next).Id);
    }

    [Fact]
    public void Pending_install_reserves_ports_and_cannot_register_a_different_folder()
    {
        using var factory = new AgentTestFactory();
        using var client = factory.CreateClientWithToken(AgentTestFactory.AdminToken);
        var registry = factory.Services.GetRequiredService<ServerRegistry>();
        var store = factory.Services.GetRequiredService<ServerStore>();
        var root = Path.Combine(factory.TempRoot, "gamma-game");
        var def = registry.Get("alpha")! with
        {
            Id = "gamma", Name = "Gamma", GuestWorkingDir = root,
            GuestExePath = Path.Combine(root, "server.bin"), DiscordWebhookUrl = null,
            NetworkPorts = [new NetworkPort("Game", NetworkProtocol.Tcp, 32123)]
        };
        using var reservation = store.ReserveInstallation(def, root);
        var different = def with { Id = "delta", GuestWorkingDir = root + "-other", GuestExePath = Path.Combine(root + "-other", "server.bin") };
        Assert.Throws<InvalidOperationException>(() => store.Add(different));
        Assert.Throws<InvalidOperationException>(() => reservation.Register(different));
        Assert.Throws<InvalidOperationException>(() => reservation.Register(def with { GuestWorkingDir = root + "-other" }));
        Assert.Null(registry.Get("gamma"));
    }
}
