using Microsoft.Extensions.Options;
using ServerInfinite.Models.Config;
using ServerInfinite.Operator;

namespace Server.Tests;

/// <summary>[2026-12-17 server accounts] Operator access for tests: an in-memory account store with one admin
/// ("admin" / <see cref="Password"/>, unless another password is given), and <see cref="AdminSession"/> signs that admin in. Since 2026-12-17 everyone signs in, the server PC included.</summary>
public static class TestOperators
{
    public const string Admin = "admin";
    public const string Password = "operator-pass";

    public static OperatorAccess With(CardServerConfig cfg, Func<DateTime>? clock = null, string password = Password)
    {
        var store = OperatorAccountStore.InMemory();
        var r = store.Create(Admin, password, OperatorAccount.RoleAdmin, null);
        if (!r.Ok) throw new InvalidOperationException(r.Error);
        return new OperatorAccess(Options.Create(cfg), clock, store);
    }

    /// <summary>A signed-in admin session for an access made by <see cref="With"/>.</summary>
    public static string AdminSession(OperatorAccess access)
    {
        if (access.Login(System.Net.IPAddress.Parse("192.168.1.2"), Admin, Password, out var s) != OperatorAccess.LoginResult.Ok || s is null)
            throw new InvalidOperationException("test admin sign-in failed");
        return s;
    }

    public static OperatorAccess Empty(CardServerConfig cfg, Func<DateTime>? clock = null, OperatorSetupCode? code = null) =>
        new(Options.Create(cfg), clock, OperatorAccountStore.InMemory(), code);
}
