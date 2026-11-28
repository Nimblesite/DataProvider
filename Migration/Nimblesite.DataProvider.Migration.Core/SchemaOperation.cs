namespace Nimblesite.DataProvider.Migration.Core;

/// <summary>
/// Base type for schema migration operations.
/// Pattern match to get specific operation details.
/// </summary>
public abstract record SchemaOperation
{
    /// <summary>
    /// Prevents external inheritance - this makes the type hierarchy "closed".
    /// </summary>
    private protected SchemaOperation() { }
}

/// <summary>
/// Create a new table.
/// </summary>
public sealed record CreateTableOperation(TableDefinition Table) : SchemaOperation;

/// <summary>
/// Recreate a table in place: create <paramref name="Table"/>, copy
/// <paramref name="CopyColumns"/>, drop the old table, rename, then re-run
/// <paramref name="DependentObjectSql"/> (indexes and triggers). Planned by
/// providers that cannot ALTER constraints (SQLite). Implements [MIG-SQLITE-REBUILD].
/// </summary>
public sealed record RebuildTableOperation(
    TableDefinition Table,
    IReadOnlyList<string> CopyColumns,
    IReadOnlyList<string> DependentObjectSql,
    bool Destructive
) : SchemaOperation;

/// <summary>
/// Add a column to an existing table.
/// </summary>
public sealed record AddColumnOperation(string Schema, string TableName, ColumnDefinition Column)
    : SchemaOperation;

/// <summary>
/// Allow NULL values in an existing column. Implements [MIG-EXISTING-DATABASE-UPGRADE].
/// </summary>
public sealed record MakeColumnNullableOperation(string Schema, string TableName, string ColumnName)
    : SchemaOperation;

/// <summary>
/// Create an index on a table.
/// </summary>
public sealed record CreateIndexOperation(string Schema, string TableName, IndexDefinition Index)
    : SchemaOperation;

/// <summary>
/// Add a foreign key constraint.
/// </summary>
public sealed record AddForeignKeyOperation(
    string Schema,
    string TableName,
    ForeignKeyDefinition ForeignKey
) : SchemaOperation;

/// <summary>
/// Add a check constraint.
/// </summary>
public sealed record AddCheckConstraintOperation(
    string Schema,
    string TableName,
    CheckConstraintDefinition CheckConstraint
) : SchemaOperation;

/// <summary>
/// Add a unique constraint.
/// </summary>
public sealed record AddUniqueConstraintOperation(
    string Schema,
    string TableName,
    UniqueConstraintDefinition UniqueConstraint
) : SchemaOperation;

// ═══════════════════════════════════════════════════════════════════
// POSTGRES SUPPORT OBJECTS - Implements [RLS-PG-SUPPORT-DDL]
// ═══════════════════════════════════════════════════════════════════

/// <summary>
/// Create or alter a PostgreSQL role and its declared membership grants.
/// </summary>
public sealed record CreateOrAlterRoleOperation(PostgresRoleDefinition Role) : SchemaOperation;

/// <summary>
/// Create or replace a PostgreSQL function and declared EXECUTE grants.
/// </summary>
public sealed record CreateOrReplaceFunctionOperation(PostgresFunctionDefinition Function)
    : SchemaOperation;

/// <summary>
/// Apply a PostgreSQL schema or table grant.
/// </summary>
public sealed record GrantPrivilegesOperation(PostgresGrantDefinition Grant) : SchemaOperation;

// ═══════════════════════════════════════════════════════════════════
// ROW-LEVEL SECURITY - Implements [RLS-CORE-OPS]
// ═══════════════════════════════════════════════════════════════════

/// <summary>
/// Enable row-level security on a table. Additive.
/// </summary>
public sealed record EnableRlsOperation(string Schema, string TableName) : SchemaOperation;

/// <summary>
/// Set <c>FORCE ROW LEVEL SECURITY</c> on a table so RLS applies to the
/// table owner too. Postgres-only. Implements GitHub issue #37.
/// </summary>
public sealed record EnableForceRlsOperation(string Schema, string TableName) : SchemaOperation;

/// <summary>
/// Create a row-level security policy. Additive.
/// </summary>
public sealed record CreateRlsPolicyOperation(
    string Schema,
    string TableName,
    RlsPolicyDefinition Policy
) : SchemaOperation;

/// <summary>
/// Update predicates of an existing row-level security policy. Implements [RLS-DIFF].
/// </summary>
public sealed record AlterRlsPolicyOperation(
    string Schema,
    string TableName,
    RlsPolicyDefinition Policy
) : SchemaOperation;

/// <summary>
/// Atomically replace a policy when a predicate is removed or its scope changes.
/// Implements [RLS-DIFF].
/// </summary>
public sealed record ReplaceRlsPolicyOperation(
    string Schema,
    string TableName,
    RlsPolicyDefinition Policy
) : SchemaOperation;

/// <summary>
/// Create a declarative trigger guard. Additive. Implements
/// [MIG-TRIGGER-DIFF] (GitHub issue 82).
/// </summary>
public sealed record CreateTriggerOperation(
    string Schema,
    string TableName,
    TriggerDefinition Trigger
) : SchemaOperation;

// ═══════════════════════════════════════════════════════════════════
// DESTRUCTIVE OPERATIONS - Require explicit opt-in
// ═══════════════════════════════════════════════════════════════════

/// <summary>
/// Drop a table. DESTRUCTIVE - requires explicit opt-in.
/// </summary>
public sealed record DropTableOperation(string Schema, string TableName) : SchemaOperation;

/// <summary>
/// Drop a column. DESTRUCTIVE - requires explicit opt-in.
/// </summary>
public sealed record DropColumnOperation(string Schema, string TableName, string ColumnName)
    : SchemaOperation;

/// <summary>
/// Drop an index. <paramref name="Replacing"/> marks a drop that is immediately
/// followed by re-creating the same index, which loses nothing and so is not
/// a destructive operation.
/// </summary>
public sealed record DropIndexOperation(
    string Schema,
    string TableName,
    string IndexName,
    bool Replacing = false
) : SchemaOperation;

/// <summary>
/// Drop a foreign key constraint.
/// </summary>
public sealed record DropForeignKeyOperation(string Schema, string TableName, string ConstraintName)
    : SchemaOperation;

/// <summary>
/// Drop a check constraint. Implements [MIG-CHECK-CONSTRAINT-EXPRESSION-DRIFT]
/// (#57): when a declared CHECK changes its predicate but keeps the same name,
/// the diff emits a drop+add pair so the live constraint is replaced. Treated
/// as a non-destructive replacement (not a deletion) — the immediately-following
/// add restores a constraint with the same name and a stricter or different
/// predicate; if existing rows violate the new predicate the apply will error
/// loudly rather than silently corrupt data.
/// </summary>
public sealed record DropCheckConstraintOperation(
    string Schema,
    string TableName,
    string ConstraintName
) : SchemaOperation;

/// <summary>
/// Drop a PostgreSQL function. DESTRUCTIVE - requires explicit opt-in.
/// </summary>
public sealed record DropFunctionOperation(
    string Schema,
    string Name,
    IReadOnlyList<string> ArgumentTypes
) : SchemaOperation;

/// <summary>
/// Revoke a PostgreSQL schema or table grant. DESTRUCTIVE - requires explicit opt-in.
/// </summary>
public sealed record RevokePrivilegesOperation(PostgresGrantDefinition Grant) : SchemaOperation;

/// <summary>
/// Drop a row-level security policy. DESTRUCTIVE - requires explicit opt-in.
/// </summary>
public sealed record DropRlsPolicyOperation(string Schema, string TableName, string PolicyName)
    : SchemaOperation;

/// <summary>
/// Drop a declarative trigger guard -- removes an enforcement rule.
/// DESTRUCTIVE - requires explicit opt-in. Implements [MIG-TRIGGER-DIFF]
/// (GitHub issue 82).
/// </summary>
public sealed record DropTriggerOperation(string Schema, string TableName, string TriggerName)
    : SchemaOperation;

/// <summary>
/// Disable row-level security on a table. DESTRUCTIVE - requires explicit
/// opt-in because rows previously hidden by policies become visible.
/// </summary>
public sealed record DisableRlsOperation(string Schema, string TableName) : SchemaOperation;

/// <summary>
/// Drop <c>FORCE ROW LEVEL SECURITY</c> -- weakens enforcement (table owner
/// regains bypass). DESTRUCTIVE. Implements GitHub issue #37.
/// </summary>
public sealed record DisableForceRlsOperation(string Schema, string TableName) : SchemaOperation;
