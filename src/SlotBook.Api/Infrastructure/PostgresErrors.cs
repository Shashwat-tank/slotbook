using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace SlotBook.Api.Infrastructure;

public static class PostgresErrors
{
    public static bool IsExclusionViolation(this DbUpdateException ex, string? constraint = null) =>
        ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.ExclusionViolation } pg
        && (constraint is null || pg.ConstraintName == constraint);

    public static bool IsUniqueViolation(this DbUpdateException ex) =>
        ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };
}
