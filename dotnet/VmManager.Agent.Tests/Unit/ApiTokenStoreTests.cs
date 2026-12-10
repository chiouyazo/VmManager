using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using VmManager.Agent.Features.Tokens;
using VmManager.Contracts.Models;
using Xunit;

namespace VmManager.Agent.Tests.Unit;

public sealed class ApiTokenStoreTests : IDisposable
{
    private readonly TestPaths _paths = new TestPaths();
    private readonly FakeTimeProvider _time = new FakeTimeProvider(
        new DateTimeOffset(2026, 10, 30, 12, 0, 0, TimeSpan.Zero)
    );

    public void Dispose() => _paths.Dispose();

    private ApiTokenStore NewStore() =>
        new ApiTokenStore(_paths, NullLogger<ApiTokenStore>.Instance, _time);

    private (string Token, ApiTokenRecord Record) Create(
        ApiTokenStore store,
        DateTime? expires = null
    ) => store.Create("ci", ApiTokenKind.Personal, "alice", "alice", ["vm.start"], false, expires);

    [Fact]
    public void Create_ReturnsTokenWithPrefixAndNeverStoresThePlaintext()
    {
        ApiTokenStore store = NewStore();

        (string token, ApiTokenRecord record) = Create(store);

        token.Should().StartWith("vmm_" + record.Id + "_");
        string file = File.ReadAllText(Path.Combine(_paths.AppDataDir, "api-tokens.json"));
        string secret = token[(token.LastIndexOf('_') + 1)..];
        file.Should().NotContain(secret);
        record.Hash.Should().HaveLength(64);
    }

    [Fact]
    public void Validate_ReturnsRecordAndSetsLastUsed()
    {
        ApiTokenStore store = NewStore();
        (string token, ApiTokenRecord created) = Create(store);

        ApiTokenRecord? found = store.Validate(token);

        found.Should().NotBeNull();
        found!.Id.Should().Be(created.Id);
        found.LastUsedAt.Should().Be(_time.GetUtcNow().UtcDateTime);
    }

    [Theory]
    [InlineData("")]
    [InlineData("garbage")]
    [InlineData("vmm_")]
    [InlineData("vmm_abc")]
    [InlineData("vmm_abc_")]
    public void Validate_RejectsMalformedTokens(string token)
    {
        NewStore().Validate(token).Should().BeNull();
    }

    [Fact]
    public void Validate_RejectsWrongSecret()
    {
        ApiTokenStore store = NewStore();
        (string token, ApiTokenRecord record) = Create(store);

        store.Validate($"vmm_{record.Id}_wrongsecret").Should().BeNull();
        store.Validate(token).Should().NotBeNull();
    }

    [Fact]
    public void Validate_RejectsExpiredToken()
    {
        ApiTokenStore store = NewStore();
        (string token, _) = Create(store, _time.GetUtcNow().UtcDateTime.AddMinutes(5));

        store.Validate(token).Should().NotBeNull();
        _time.Advance(TimeSpan.FromMinutes(6));

        store.Validate(token).Should().BeNull();
    }

    [Fact]
    public void Revoke_StopsTokenFromValidating()
    {
        ApiTokenStore store = NewStore();
        (string token, ApiTokenRecord record) = Create(store);

        store.Revoke(record.Id).Should().BeTrue();

        store.Validate(token).Should().BeNull();
        store.Get(record.Id)!.RevokedAt.Should().NotBeNull();
    }

    [Fact]
    public void Revoke_UnknownTokenReturnsFalse()
    {
        NewStore().Revoke("nope").Should().BeFalse();
    }

    [Fact]
    public void Tokens_SurviveRestart()
    {
        ApiTokenStore first = NewStore();
        (string token, _) = Create(first);

        ApiTokenStore second = NewStore();

        second.Validate(token).Should().NotBeNull();
    }

    [Fact]
    public void Flush_PersistsLastUsedThatWasNotWrittenYet()
    {
        ApiTokenStore store = NewStore();
        (string token, ApiTokenRecord record) = Create(store);
        store.Validate(token);
        _time.Advance(TimeSpan.FromSeconds(5));
        store.Validate(token);

        store.Flush();

        NewStore().Get(record.Id)!.LastUsedAt.Should().NotBeNull();
    }

    [Fact]
    public void ToInfo_ReportsInactiveWhenRevokedOrExpired()
    {
        ApiTokenStore store = NewStore();
        (_, ApiTokenRecord record) = Create(store, _time.GetUtcNow().UtcDateTime.AddMinutes(1));

        ApiTokenStore.ToInfo(record, _time.GetUtcNow().UtcDateTime).IsActive.Should().BeTrue();
        ApiTokenStore
            .ToInfo(record, _time.GetUtcNow().UtcDateTime.AddMinutes(2))
            .IsActive.Should()
            .BeFalse();
    }
}
