using Laganor.Persistence.Audit;
using Laganor.Persistence.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Laganor.Persistence.Tests;

public sealed class AuditLogTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AppendedRecordsFormAnIntactChain()
    {
        await using var database = await TestDatabase.CreateAsync();

        var first = await database.Audit.AppendAsync(Samples.Audit("core.server-profile-created"), Ct);
        database.Time.Advance(TimeSpan.FromSeconds(1));
        var second = await database.Audit.AppendAsync(
            new AuditEntry { Action = "core.service-started", Outcome = AuditOutcome.Success },
            Ct);
        var third = await database.Audit.AppendAsync(Samples.Audit("auth.login", actor: "mallory") with { Outcome = AuditOutcome.Denied }, Ct);

        Assert.Equal([1L, 2L, 3L], new[] { first.Sequence, second.Sequence, third.Sequence });
        Assert.Equal(AuditActor.System, second.Actor);
        Assert.Equal("{\"field\":\"cron\",\"count\":2}", first.Detail);
        Assert.Equal(TestDatabase.Start, first.OccurredUtc);
        Assert.Equal(AuditChainVerification.Intact(3), await database.Audit.VerifyAsync(Ct));
        Assert.Equal(1, database.Scalar("SELECT COUNT(*) FROM audit_log WHERE sequence = 1 AND previous_hash = zeroblob(32) AND length(hash) = 32"));
        Assert.Equal(1, database.Scalar("SELECT COUNT(*) FROM audit_log a JOIN audit_log b ON b.sequence = a.sequence + 1 WHERE a.sequence = 2 AND b.previous_hash = a.hash"));
    }

    [Fact]
    public async Task AnEmptyLogVerifies()
    {
        await using var database = await TestDatabase.CreateAsync();

        Assert.Equal(AuditChainVerification.Intact(0), await database.Audit.VerifyAsync(Ct));
    }

    [Fact]
    public async Task TheChainKeyIsCreatedInTheSecretStoreOnFirstUseAndReused()
    {
        await using var database = await TestDatabase.CreateAsync();
        Assert.False(database.Secrets.Exists(AuditLog.ChainKeySecretName));

        await database.Audit.AppendAsync(Samples.Audit("core.first"), Ct);
        var key = database.Secrets.GetBytes(AuditLog.ChainKeySecretName)!;
        await database.Provider.DisposeAsync();
        await using var restarted = database.Reopen();
        await restarted.Audit.AppendAsync(Samples.Audit("core.second"), Ct);

        Assert.Equal(32, key.Length);
        Assert.Equal(key, restarted.Secrets.GetBytes(AuditLog.ChainKeySecretName));
        Assert.Equal(AuditChainVerification.Intact(2), await restarted.Audit.VerifyAsync(Ct));
        Assert.Equal(0, restarted.Scalar($"SELECT COUNT(*) FROM audit_log WHERE detail LIKE '%{Convert.ToHexString(key)}%'"));
    }

    [Fact]
    public async Task ALostChainKeyBreaksTheChainAtTheFirstRecord()
    {
        await using var database = await TestDatabase.CreateAsync();
        await database.Audit.AppendAsync(Samples.Audit("core.first"), Ct);
        await database.Provider.DisposeAsync();
        database.Secrets.Delete(AuditLog.ChainKeySecretName);

        await using var restarted = database.Reopen();
        var result = await restarted.Audit.VerifyAsync(Ct);

        Assert.Equal(AuditChainVerification.Broken(0, 1, AuditChainFailure.HashMismatch), result);
    }

    [Fact]
    public async Task EditingARecordInTheFileIsDetected()
    {
        await using var database = await TestDatabase.CreateAsync();
        for (var i = 1; i <= 4; i++)
        {
            await database.Audit.AppendAsync(Samples.Audit($"core.step-{i}"), Ct);
        }

        Tamper(database, "UPDATE audit_log SET actor_name = 'someone-else' WHERE sequence = 3");

        Assert.Equal(AuditChainVerification.Broken(2, 3, AuditChainFailure.HashMismatch), await database.Audit.VerifyAsync(Ct));
    }

    [Fact]
    public async Task ReplacingAStoredHashIsDetected()
    {
        await using var database = await TestDatabase.CreateAsync();
        for (var i = 1; i <= 3; i++)
        {
            await database.Audit.AppendAsync(Samples.Audit($"core.step-{i}"), Ct);
        }

        Tamper(database, "UPDATE audit_log SET hash = randomblob(32) WHERE sequence = 2");

        var result = await database.Audit.VerifyAsync(Ct);

        Assert.False(result.IsIntact);
        Assert.Equal(2, result.BrokenAtSequence);
        Assert.Equal(AuditChainFailure.HashMismatch, result.Failure);
    }

    [Fact]
    public async Task DeletingARecordInTheFileIsDetected()
    {
        await using var database = await TestDatabase.CreateAsync();
        for (var i = 1; i <= 4; i++)
        {
            await database.Audit.AppendAsync(Samples.Audit($"core.step-{i}"), Ct);
        }

        Tamper(database, "DELETE FROM audit_log WHERE sequence = 2");

        Assert.Equal(AuditChainVerification.Broken(1, 2, AuditChainFailure.SequenceGap), await database.Audit.VerifyAsync(Ct));
    }

    [Fact]
    public async Task RenumberingAfterADeletionIsDetected()
    {
        await using var database = await TestDatabase.CreateAsync();
        for (var i = 1; i <= 3; i++)
        {
            await database.Audit.AppendAsync(Samples.Audit($"core.step-{i}"), Ct);
        }

        Tamper(database, "DELETE FROM audit_log WHERE sequence = 2; UPDATE audit_log SET sequence = 2 WHERE sequence = 3;");

        Assert.Equal(AuditChainVerification.Broken(1, 2, AuditChainFailure.PreviousHashMismatch), await database.Audit.VerifyAsync(Ct));
    }

    [Fact]
    public async Task TheContextRefusesToUpdateOrDeleteAuditRecords()
    {
        await using var database = await TestDatabase.CreateAsync();
        await database.Audit.AppendAsync(Samples.Audit("core.first"), Ct);

        await using (var db = database.CreateContext())
        {
            var record = await db.AuditLog.SingleAsync(Ct);
            record.ActorName = "someone-else";
            var update = await Assert.ThrowsAsync<PersistenceException>(() => db.SaveChangesAsync(Ct));
            Assert.Equal(PersistenceErrors.AuditRecordImmutable, update.Code);
        }

        await using (var db = database.CreateContext())
        {
            db.AuditLog.Remove(await db.AuditLog.SingleAsync(Ct));
            var delete = Assert.Throws<PersistenceException>(() => db.SaveChanges());
            Assert.Equal(PersistenceErrors.AuditRecordImmutable, delete.Code);
        }

        Assert.Equal(AuditChainVerification.Intact(1), await database.Audit.VerifyAsync(Ct));
    }

    [Fact]
    public async Task TriggersRefuseUpdatesAndDeletesThatBypassTheContext()
    {
        await using var database = await TestDatabase.CreateAsync();
        await database.Audit.AppendAsync(Samples.Audit("core.first"), Ct);

        var rawUpdate = Assert.Throws<SqliteException>(() => database.Execute("UPDATE audit_log SET actor_name = 'x'"));
        var rawDelete = Assert.Throws<SqliteException>(() => database.Execute("DELETE FROM audit_log"));
        await using var db = database.CreateContext();
        var bulkUpdate = await Assert.ThrowsAnyAsync<Exception>(
            () => db.AuditLog.ExecuteUpdateAsync(s => s.SetProperty(a => a.ActorName, "x"), Ct));
        var bulkDelete = await Assert.ThrowsAnyAsync<Exception>(() => db.AuditLog.ExecuteDeleteAsync(Ct));

        Assert.Contains(AuditLogTriggers.AbortMessage, rawUpdate.Message, StringComparison.Ordinal);
        Assert.Contains(AuditLogTriggers.AbortMessage, rawDelete.Message, StringComparison.Ordinal);
        Assert.Contains(AuditLogTriggers.AbortMessage, (bulkUpdate.InnerException ?? bulkUpdate).Message, StringComparison.Ordinal);
        Assert.Contains(AuditLogTriggers.AbortMessage, (bulkDelete.InnerException ?? bulkDelete).Message, StringComparison.Ordinal);
        Assert.Equal(1, database.Scalar("SELECT COUNT(*) FROM audit_log WHERE actor_name = 'alice'"));
    }

    [Fact]
    public async Task QueriesFilterByTimeActorAndActionAndPage()
    {
        await using var database = await TestDatabase.CreateAsync();
        await database.Audit.AppendAsync(Samples.Audit("auth.login", "alice"), Ct);
        database.Time.Advance(TimeSpan.FromHours(1));
        await database.Audit.AppendAsync(Samples.Audit("auth.login", "bob"), Ct);
        database.Time.Advance(TimeSpan.FromHours(1));
        await database.Audit.AppendAsync(Samples.Audit("core.server-profile-updated", "alice"), Ct);
        database.Time.Advance(TimeSpan.FromHours(1));
        await database.Audit.AppendAsync(Samples.Audit("auth.logout", "alice"), Ct);

        var alice = await database.Audit.QueryAsync(new AuditQuery { ActorName = "alice" }, Ct);
        var logins = await database.Audit.QueryAsync(new AuditQuery { Action = "auth.login" }, Ct);
        var auth = await database.Audit.QueryAsync(new AuditQuery { ActionPrefix = "auth." }, Ct);
        var window = await database.Audit.QueryAsync(
            new AuditQuery { FromUtc = TestDatabase.Start.AddHours(1), ToUtc = TestDatabase.Start.AddHours(3) }, Ct);
        var page = await database.Audit.QueryAsync(new AuditQuery { Offset = 1, Limit = 2 }, Ct);

        Assert.Equal([4L, 3L, 1L], alice.Items.Select(r => r.Sequence));
        Assert.Equal([2L, 1L], logins.Items.Select(r => r.Sequence));
        Assert.Equal([4L, 2L, 1L], auth.Items.Select(r => r.Sequence));
        Assert.Equal([3L, 2L], window.Items.Select(r => r.Sequence));
        Assert.Equal([3L, 2L], page.Items.Select(r => r.Sequence));
        Assert.Equal(4, page.TotalCount);
        Assert.True(page.HasMore);
        await Assert.ThrowsAsync<ArgumentException>(() => database.Audit.QueryAsync(new AuditQuery { ActionPrefix = "auth%" }, Ct));
    }

    [Fact]
    public async Task InvalidEntriesAreRejected()
    {
        await using var database = await TestDatabase.CreateAsync();
        var hugeDetail = new System.Text.Json.Nodes.JsonObject { ["blob"] = new string('x', 5000) };

        var ex = await Assert.ThrowsAsync<PersistenceValidationException>(() => database.Audit.AppendAsync(
            new AuditEntry { Action = "NotNamespaced", Actor = new AuditActor(null, " "), Detail = hugeDetail },
            Ct));

        Assert.Equal(["action", "actor.name", "detail"], ex.Errors.Select(e => e.Field));
        Assert.Equal(0, database.Scalar("SELECT COUNT(*) FROM audit_log"));
    }

    [Fact]
    public async Task ConcurrentAppendsKeepTheChainContiguous()
    {
        await using var database = await TestDatabase.CreateAsync();
        await using var second = database.Reopen();

        await Task.WhenAll(Enumerable.Range(0, 40).Select(i =>
            (i % 2 == 0 ? database.Audit : second.Audit).AppendAsync(Samples.Audit($"core.parallel-{i}"), Ct)));

        Assert.Equal(AuditChainVerification.Intact(40), await database.Audit.VerifyAsync(Ct));
        Assert.Equal(40, database.Scalar("SELECT MAX(sequence) FROM audit_log"));
    }

    private static void Tamper(TestDatabase database, string sql)
        => database.Execute(
            $"DROP TRIGGER {AuditLogTriggers.NoUpdateName}; DROP TRIGGER {AuditLogTriggers.NoDeleteName}; {sql}; {AuditLogTriggers.CreateNoUpdate} {AuditLogTriggers.CreateNoDelete}");
}
