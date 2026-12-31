using System.Globalization;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>A secret that is longer than its store takes under one name (<see cref="LongSecrets"/>).</summary>
public class LongSecretsTests
{
    private const int Most = 100;

    private readonly MemoryCredentialStore _store = new() { Most = Most };

    private LongSecrets Secrets => new(_store, Most);

    /// <summary>One in which no two places look alike, so that parts in the wrong order show.</summary>
    private static string Secret(int length, int from = 0) => string.Join(' ', Enumerable.Range(from, length).Select(static n => n.ToString(CultureInfo.InvariantCulture)))[..length];

    [Theory]
    [InlineData(1)]
    [InlineData(Most)]
    public void OneThatFitsIsKeptAsItIsUnderItsNameAlone(int length)
    {
        Secrets.Set("login", Secret(length));

        _store.Kept.ShouldBe([new("login", Secret(length))]);
        Secrets.Get("login").ShouldBe(Secret(length));
    }

    [Theory]
    [InlineData(Most + 1)]
    [InlineData(2 * Most)]
    [InlineData(50 * Most)]
    public void OneThatDoesNotFitGoesOnUnderFurtherNames(int length)
    {
        Secrets.Set("login", Secret(length));

        Secrets.Get("login").ShouldBe(Secret(length));
        _store.Kept.Keys.ShouldBeSubsetOf(["login", .. Enumerable.Range(2, _store.Kept.Count - 1).Select(static part => $"login.{part}")]);
        _store.Kept.Count.ShouldBeGreaterThan(1);
    }

    [Theory]
    [InlineData(null, 0)]
    [InlineData(20, 1)]
    [InlineData(2 * Most, 3)]
    public void WhatTakesThePlaceOfALongOneLeavesNothingOfIt(int? length, int names)
    {
        var next = length is { } some ? Secret(some, from: 1000) : null;
        Secrets.Set("login", Secret(20 * Most));

        Secrets.Set("login", next);

        Secrets.Get("login").ShouldBe(next);
        _store.Kept.Count.ShouldBe(names);
    }

    [Fact]
    public void PartsOfTwoWritingsAreNoSecretAndTheNextOneTakesTheirPlace()
    {
        Secrets.Set("login", Secret(5 * Most, from: 1000));
        var broken = _store.Kept["login.3"];
        Secrets.Set("login", Secret(5 * Most));

        _store.Kept["login.3"] = broken;
        Secrets.Get("login").ShouldBeNull();
        _store.Kept.TryRemove("login.3", out _);
        Secrets.Get("login").ShouldBeNull();

        Secrets.Set("login", Secret(5 * Most));
        Secrets.Get("login").ShouldBe(Secret(5 * Most));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(20)]
    public void AChangeThatBrokeOffIsFinishedByTheNext(int? length)
    {
        Secrets.Set("login", Secret(5 * Most));
        var names = _store.Kept.Count;
        (_store.Refuses, _store.StillTakes) = (new IOException("the power is gone"), 2);
        Should.Throw<IOException>(() => Secrets.Set("login", null));
        _store.Kept.Count.ShouldBe(names - 2);
        Secrets.Get("login").ShouldBeNull("half of it is no secret");
        _store.Refuses = null;

        Secrets.Set("login", length is { } some ? Secret(some) : null);

        _store.Kept.Count.ShouldBe(length is null ? 0 : 1);
    }

    [Fact]
    public void OneThatLooksLikeTheFirstOfSomePartsIsReadBackAsItIs()
    {
        Secrets.Set("login", "in-parts:3:0a1b2c3d:the rest");

        Secrets.Get("login").ShouldBe("in-parts:3:0a1b2c3d:the rest");
    }

    [Theory]
    [InlineData("")]
    [InlineData("x")]
    public void ACharacterIsNotCutInHalf(string before)
    {
        var secret = before + string.Concat(Enumerable.Repeat("\U0001F511", 2 * Most));

        Secrets.Set("login", secret);

        Secrets.Get("login").ShouldBe(secret);
    }
}
