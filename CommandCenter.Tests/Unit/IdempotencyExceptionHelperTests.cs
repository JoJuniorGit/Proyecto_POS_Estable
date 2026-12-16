using Backend.API.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Sales.Module.Services;
using Xunit;

namespace CommandCenter.Tests.Unit;

public class IdempotencyExceptionHelperTests
{
    private static Npgsql.PostgresException CreatePostgresUniqueViolation(
        string message = "duplicate key value violates unique constraint",
        string? constraintName = null)
        => new(message, "ERROR", "ERROR", "23505", constraintName: constraintName);

    [Fact]
    public void IsIdempotentRequestUniqueViolation_Postgres23505WithIdempotentRequestsConstraint_ReturnsTrue()
    {
        var ex = new DbUpdateException(
            "An error occurred while saving the entity changes.",
            CreatePostgresUniqueViolation(constraintName: "IX_IdempotentRequests_Key_RequestPath"));

        Assert.True(IdempotencyExceptionHelper.IsIdempotentRequestUniqueViolation(ex));
    }

    [Fact]
    public void IsIdempotentRequestUniqueViolation_Postgres23505WithUnrelatedConstraint_ReturnsFalse()
    {
        var ex = new DbUpdateException(
            "An error occurred while saving the entity changes.",
            CreatePostgresUniqueViolation(constraintName: "IX_Products_Barcode"));

        Assert.False(IdempotencyExceptionHelper.IsIdempotentRequestUniqueViolation(ex));
    }

    [Fact]
    public void IsIdempotentRequestUniqueViolation_Postgres23505WithEmptyConstraintAndUnrelatedMessage_ReturnsFalse()
    {
        var ex = new DbUpdateException(
            "An error occurred while saving the entity changes.",
            CreatePostgresUniqueViolation("duplicate key value violates unique constraint"));

        Assert.False(IdempotencyExceptionHelper.IsIdempotentRequestUniqueViolation(ex));
    }

    [Fact]
    public void IsIdempotentRequestUniqueViolation_Postgres23505WithEmptyConstraintAndIdempotentRequestsMessage_ReturnsTrue()
    {
        var ex = new DbUpdateException(
            "An error occurred while saving the entity changes.",
            CreatePostgresUniqueViolation("duplicate key value violates unique constraint IdempotentRequests"));

        Assert.True(IdempotencyExceptionHelper.IsIdempotentRequestUniqueViolation(ex));
    }

    [Fact]
    public void IsIdempotentRequestUniqueViolation_Postgres23505ConstraintNameMatchIsCaseInsensitive_ReturnsTrue()
    {
        var ex = new DbUpdateException(
            "An error occurred while saving the entity changes.",
            CreatePostgresUniqueViolation(constraintName: "ix_idempotentrequests_key_requestpath"));

        Assert.True(IdempotencyExceptionHelper.IsIdempotentRequestUniqueViolation(ex));
    }

    [Fact]
    public void IsIdempotentRequestUniqueViolation_SqliteUniqueConstraintOnIdempotentRequests_ReturnsTrue()
    {
        const string message = "SQLite Error 19: 'UNIQUE constraint failed: IdempotentRequests.Key, IdempotentRequests.RequestPath'.";
        var ex = new DbUpdateException(message, new SqliteException(message, 19));

        Assert.True(IdempotencyExceptionHelper.IsIdempotentRequestUniqueViolation(ex));
    }

    [Fact]
    public void IsIdempotentRequestUniqueViolation_SqliteUniqueConstraintOnOtherTable_ReturnsFalse()
    {
        const string message = "SQLite Error 19: 'UNIQUE constraint failed: index 'IX_Customers_CedulaOrRif''.";
        var ex = new DbUpdateException(message, new SqliteException(message, 19));

        Assert.False(IdempotencyExceptionHelper.IsIdempotentRequestUniqueViolation(ex));
    }

    [Fact]
    public void IsIdempotentRequestUniqueViolation_GenericConflictMessage_ReturnsFalse()
    {
        var ex = new DbUpdateException("conflict");

        Assert.False(IdempotencyExceptionHelper.IsIdempotentRequestUniqueViolation(ex));
    }

    [Fact]
    public void IsIdempotentRequestUniqueViolation_Postgres23505DeepInInnerExceptionChain_ReturnsTrue()
    {
        var ex = new DbUpdateException(
            "outer error",
            new InvalidOperationException(
                "middle wrapper",
                new System.ArgumentException(
                    "inner wrapper",
                    CreatePostgresUniqueViolation(constraintName: "IX_IdempotentRequests_Key_RequestPath"))));

        Assert.True(IdempotencyExceptionHelper.IsIdempotentRequestUniqueViolation(ex));
    }

    [Fact]
    public void IsIdempotentRequestUniqueViolation_SqliteUniqueConstraintDeepInInnerExceptionChain_ReturnsTrue()
    {
        const string message = "SQLite Error 19: 'UNIQUE constraint failed: IdempotentRequests.Key, IdempotentRequests.RequestPath'.";
        var ex = new DbUpdateException(
            "outer error",
            new InvalidOperationException(
                "middle wrapper",
                new System.ArgumentException("inner wrapper", new SqliteException(message, 19))));

        Assert.True(IdempotencyExceptionHelper.IsIdempotentRequestUniqueViolation(ex));
    }

    [Fact]
    public void IsIdempotentRequestUniqueViolation_WithUnrelatedPostgres23505AndIdempotentRequestsOuterMessage_ReturnsFalse()
    {
        var ex = new DbUpdateException(
            "IdempotentRequests collision wrapper",
            CreatePostgresUniqueViolation(constraintName: "IX_Products_Barcode"));

        Assert.False(IdempotencyExceptionHelper.IsIdempotentRequestUniqueViolation(ex));
    }

    [Fact]
    public void ExistingUniqueViolationWrappers_DelegateToSharedHelper()
    {
        const string sqliteMessage = "SQLite Error 19: 'UNIQUE constraint failed: IdempotentRequests.Key, IdempotentRequests.RequestPath'.";
        var matching = new DbUpdateException(sqliteMessage, new SqliteException(sqliteMessage, 19));
        var unrelated = new DbUpdateException(
            "duplicate key",
            CreatePostgresUniqueViolation(constraintName: "IX_Products_Barcode"));

        Assert.True(IdempotencyRequestResolver.IsIdempotencyUniqueViolation(matching));
        Assert.False(IdempotencyRequestResolver.IsIdempotencyUniqueViolation(unrelated));
        Assert.True(CashDrawerIdempotencyStore.IsUniqueViolation(matching));
        Assert.False(CashDrawerIdempotencyStore.IsUniqueViolation(unrelated));
    }
}
