namespace Nimblesite.DataProvider.Migration.Core;

/// <summary>
/// Calculates the difference between two schema definitions.
/// Produces a list of operations to transform current schema into desired schema.
/// </summary>
/// <example>
/// <code>
/// // Compare current database schema against desired schema
/// var currentSchema = await schemaInspector.InspectAsync(connection);
/// var desiredSchema = Schema.Define("mydb")
///     .Table("users", t => t
///         .Column("id", PortableTypes.Uuid, c => c.PrimaryKey())
///         .Column("email", PortableTypes.VarChar(255), c => c.NotNull())
///         .Column("name", PortableTypes.VarChar(100)))  // New column
///     .Build();
///
/// // Calculate safe (additive-only) migration operations
/// var result = SchemaDiff.Calculate(currentSchema, desiredSchema);
/// if (result is OperationsResult.Ok&lt;IReadOnlyList&lt;SchemaOperation&gt;, MigrationError&gt; ok)
/// {
///     foreach (var op in ok.Value)
///     {
///         var ddl = ddlGenerator.Generate(op);
///         await connection.ExecuteAsync(ddl);
///     }
/// }
///
/// // Or allow destructive changes (DROP operations)
/// var destructiveResult = SchemaDiff.Calculate(
///     currentSchema, desiredSchema, allowDestructive: true);
/// </code>
/// </example>
public static partial class SchemaDiff
{
    /// <summary>
    /// Calculate operations needed to transform current schema into desired schema.
    /// By default, only produces additive operations (safe upgrades).
    /// </summary>
    /// <param name="current">Current database schema</param>
    /// <param name="desired">Desired target schema</param>
    /// <param name="allowDestructive">If true, include DROP operations</param>
    /// <param name="logger">Logger for diagnostics</param>
    /// <returns>List of operations to apply</returns>
    public static OperationsResult Calculate(
        SchemaDefinition current,
        SchemaDefinition desired,
        bool allowDestructive = false,
        ILogger? logger = null
    )
    {
        try
        {
            var operations = new List<SchemaOperation>();
            var rlsOperations = new List<SchemaOperation>();
            var foreignKeyAdditions = new List<SchemaOperation>();
            var triggerOperations = new List<SchemaOperation>();

            operations.AddRange(CalculateRoleDiff(current, desired, logger));

            // Use table name only for matching (schema-agnostic comparison)
            // This handles differences between SQLite (main) and Postgres (public) default schemas
            var currentTables = current.Tables.ToDictionary(t => t.Name.ToLowerInvariant());

            // Find tables to create or update
            foreach (var desiredTable in desired.Tables)
            {
                var key = desiredTable.Name.ToLowerInvariant();

                if (!currentTables.TryGetValue(key, out var currentTable))
                {
                    // Table doesn't exist - create it
                    logger?.LogDebug(
                        "Table {Schema}.{Table} not found, will create",
                        desiredTable.Schema,
                        desiredTable.Name
                    );
                    operations.Add(new CreateTableOperation(desiredTable));

                    // Also create operations for any indexes on the new table
                    foreach (var index in desiredTable.Indexes)
                    {
                        logger?.LogDebug(
                            "Creating index {Index} on new table {Schema}.{Table}",
                            index.Name,
                            desiredTable.Schema,
                            desiredTable.Name
                        );
                        operations.Add(
                            new CreateIndexOperation(desiredTable.Schema, desiredTable.Name, index)
                        );
                    }

                    rlsOperations.AddRange(
                        CalculateRlsDiff(null, desiredTable, allowDestructive, logger)
                    );
                    triggerOperations.AddRange(
                        CalculateTriggerDiff(null, desiredTable, allowDestructive, logger)
                    );
                }
                else
                {
                    // Table exists - check for column additions
                    var columnOps = CalculateColumnDiff(
                        currentTable,
                        desiredTable,
                        allowDestructive,
                        logger
                    );
                    var fkOps = CalculateForeignKeyDiff(
                        currentTable,
                        desiredTable,
                        allowDestructive,
                        logger
                    );
                    operations.AddRange(fkOps.OfType<DropForeignKeyOperation>());
                    operations.AddRange(columnOps);

                    // Check for index additions
                    var indexOps = CalculateIndexDiff(
                        currentTable,
                        desiredTable,
                        allowDestructive,
                        logger
                    );
                    operations.AddRange(indexOps);

                    // Add foreign keys after all referenced tables and columns exist.
                    foreignKeyAdditions.AddRange(fkOps.OfType<AddForeignKeyOperation>());

                    var uniqueOps = CalculateUniqueConstraintDiff(
                        currentTable,
                        desiredTable,
                        allowDestructive,
                        logger
                    );
                    operations.AddRange(uniqueOps);

                    var checkOps = CalculateCheckConstraintDiff(currentTable, desiredTable, logger);
                    operations.AddRange(checkOps);

                    rlsOperations.AddRange(
                        CalculateRlsDiff(currentTable, desiredTable, allowDestructive, logger)
                    );
                    triggerOperations.AddRange(
                        CalculateTriggerDiff(currentTable, desiredTable, allowDestructive, logger)
                    );
                }
            }

            // Find tables to drop (only if destructive allowed)
            if (allowDestructive)
            {
                // Use table name only for matching (schema-agnostic)
                var desiredTableNames = desired
                    .Tables.Select(t => t.Name.ToLowerInvariant())
                    .ToHashSet();

                foreach (var currentTable in current.Tables)
                {
                    var exists = desiredTableNames.Contains(currentTable.Name.ToLowerInvariant());

                    if (!exists)
                    {
                        logger?.LogWarning(
                            "Table {Schema}.{Table} will be DROPPED",
                            currentTable.Schema,
                            currentTable.Name
                        );
                        operations.Add(
                            new DropTableOperation(currentTable.Schema, currentTable.Name)
                        );
                    }
                }
            }

            var functionOps = CalculateFunctionDiff(current, desired, allowDestructive, logger)
                .ToList();
            var grantOps = CalculateGrantDiff(current, desired, allowDestructive, logger).ToList();

            operations.AddRange(foreignKeyAdditions);
            operations.AddRange(functionOps.Where(op => !IsSupportCleanupOperation(op)));
            operations.AddRange(grantOps.Where(op => !IsSupportCleanupOperation(op)));
            operations.AddRange(rlsOperations);
            operations.AddRange(triggerOperations);
            operations.AddRange(functionOps.Where(IsSupportCleanupOperation));
            operations.AddRange(grantOps.Where(IsSupportCleanupOperation));

            return new OperationsResult.Ok<IReadOnlyList<SchemaOperation>, MigrationError>(
                operations.AsReadOnly()
            );
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "Error calculating schema diff");
            return new OperationsResult.Error<IReadOnlyList<SchemaOperation>, MigrationError>(
                MigrationError.FromException(ex)
            );
        }
    }

    private static IEnumerable<SchemaOperation> CalculateColumnDiff(
        TableDefinition current,
        TableDefinition desired,
        bool allowDestructive,
        ILogger? logger
    )
    {
        var currentColumns = current.Columns.ToDictionary(
            c => c.Name,
            StringComparer.OrdinalIgnoreCase
        );

        // Add new columns
        foreach (var desiredColumn in desired.Columns)
        {
            if (!currentColumns.TryGetValue(desiredColumn.Name, out var currentColumn))
            {
                logger?.LogDebug(
                    "Column {Schema}.{Table}.{Column} not found, will add",
                    desired.Schema,
                    desired.Name,
                    desiredColumn.Name
                );
                yield return new AddColumnOperation(desired.Schema, desired.Name, desiredColumn);
            }
            else if (
                !currentColumn.IsNullable
                && desiredColumn.IsNullable
                && !PrimaryKeyNullability.UsesPlatformDefault(desired, desiredColumn)
            )
            {
                yield return new MakeColumnNullableOperation(
                    desired.Schema,
                    desired.Name,
                    desiredColumn.Name
                );
            }
        }

        // Drop removed columns (only if destructive allowed)
        if (allowDestructive)
        {
            var desiredColumns = desired.Columns.ToDictionary(
                c => c.Name,
                StringComparer.OrdinalIgnoreCase
            );

            foreach (var currentColumn in current.Columns)
            {
                if (!desiredColumns.ContainsKey(currentColumn.Name))
                {
                    logger?.LogWarning(
                        "Column {Schema}.{Table}.{Column} will be DROPPED",
                        current.Schema,
                        current.Name,
                        currentColumn.Name
                    );
                    yield return new DropColumnOperation(
                        current.Schema,
                        current.Name,
                        currentColumn.Name
                    );
                }
            }
        }
    }

    private static IEnumerable<SchemaOperation> CalculateIndexDiff(
        TableDefinition current,
        TableDefinition desired,
        bool allowDestructive,
        ILogger? logger
    )
    {
        var currentIndexes = current.Indexes.ToDictionary(
            i => i.Name,
            StringComparer.OrdinalIgnoreCase
        );

        // Add new indexes
        foreach (var desiredIndex in desired.Indexes)
        {
            if (!currentIndexes.TryGetValue(desiredIndex.Name, out var currentIndex))
            {
                logger?.LogDebug(
                    "Index {IndexName} on {Schema}.{Table} not found, will create",
                    desiredIndex.Name,
                    desired.Schema,
                    desired.Name
                );
                yield return new CreateIndexOperation(desired.Schema, desired.Name, desiredIndex);
            }
            // Implements [MIG-POSTGRES-CATALOG-EQUIVALENT-EXPRESSIONS]: a changed
            // partial-index predicate is replaced, mirroring check constraints,
            // using the verifier's own equality so the two can never disagree.
            else if (!SchemaIntegrityVerifier.SameSql(currentIndex.Filter, desiredIndex.Filter))
            {
                logger?.LogDebug(
                    "Index {IndexName} on {Schema}.{Table} filter drifted, will replace",
                    desiredIndex.Name,
                    desired.Schema,
                    desired.Name
                );
                yield return new DropIndexOperation(
                    desired.Schema,
                    desired.Name,
                    desiredIndex.Name,
                    Replacing: true
                );
                yield return new CreateIndexOperation(desired.Schema, desired.Name, desiredIndex);
            }
        }

        // Drop removed indexes (only if destructive allowed)
        if (allowDestructive)
        {
            var desiredIndexes = desired.Indexes.ToDictionary(
                i => i.Name,
                StringComparer.OrdinalIgnoreCase
            );

            foreach (var currentIndex in current.Indexes)
            {
                if (!desiredIndexes.ContainsKey(currentIndex.Name))
                {
                    logger?.LogDebug("Index {IndexName} will be dropped", currentIndex.Name);
                    yield return new DropIndexOperation(
                        current.Schema,
                        current.Name,
                        currentIndex.Name
                    );
                }
            }
        }
    }

    // Implements [RLS-DIFF].
    private static IEnumerable<SchemaOperation> CalculateRlsDiff(
        TableDefinition? current,
        TableDefinition desired,
        bool allowDestructive,
        ILogger? logger
    )
    {
        var desiredRls = desired.RowLevelSecurity;
        var currentRls = current?.RowLevelSecurity;

        var desiredEnabled = desiredRls?.Enabled == true;
        var currentEnabled = currentRls?.Enabled == true;

        if (desiredEnabled && !currentEnabled)
        {
            logger?.LogDebug("Enabling RLS on {Schema}.{Table}", desired.Schema, desired.Name);
            yield return new EnableRlsOperation(desired.Schema, desired.Name);
        }

        // Implements [RLS-DIFF] for FORCE (issue #37).
        var desiredForced = desiredRls?.Forced == true;
        var currentForced = currentRls?.Forced == true;
        if (desiredEnabled && desiredForced && !currentForced)
        {
            logger?.LogDebug("Setting FORCE RLS on {Schema}.{Table}", desired.Schema, desired.Name);
            yield return new EnableForceRlsOperation(desired.Schema, desired.Name);
        }

        var currentPolicies =
            currentRls?.Policies.ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase)
            ?? new Dictionary<string, RlsPolicyDefinition>(StringComparer.OrdinalIgnoreCase);

        if (desiredEnabled)
        {
            foreach (var policy in desiredRls!.Policies)
            {
                if (!currentPolicies.TryGetValue(policy.Name, out var currentPolicy))
                {
                    logger?.LogDebug(
                        "Creating RLS policy {Policy} on {Schema}.{Table}",
                        policy.Name,
                        desired.Schema,
                        desired.Name
                    );
                    yield return new CreateRlsPolicyOperation(desired.Schema, desired.Name, policy);
                }
                else
                {
                    // Implements [RLS-DIFF] for SQLite (issue #98): predicates
                    // are read from the RLS triggers/secure view, so a changed
                    // predicate drifts exactly like on Postgres. SQLite cannot
                    // ALTER a trigger or view in place, so drift is emitted as
                    // a replacement. Unknown live predicates must also be
                    // reconciled rather than silently preserving security drift.
                    var platform =
                        current?.Schema == "main" ? RlsPlatform.Sqlite : RlsPlatform.Postgres;
                    if (RlsPolicyPredicates.RequiresRecreate(currentPolicy, policy))
                    {
                        yield return new ReplaceRlsPolicyOperation(
                            desired.Schema,
                            desired.Name,
                            policy
                        );
                    }
                    else if (PredicateDrift(currentPolicy, policy, platform))
                    {
                        logger?.LogDebug(
                            "Replacing RLS policy {Policy} on {Schema}.{Table} after predicate change",
                            policy.Name,
                            desired.Schema,
                            desired.Name
                        );
                        yield return platform == RlsPlatform.Sqlite
                            ? new ReplaceRlsPolicyOperation(desired.Schema, desired.Name, policy)
                            : new AlterRlsPolicyOperation(desired.Schema, desired.Name, policy);
                    }
                }
            }
        }

        if (allowDestructive)
        {
            var desiredPolicyNames =
                desiredRls?.Policies.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase)
                ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (currentRls is not null)
            {
                foreach (var policy in currentRls.Policies)
                {
                    if (!desiredPolicyNames.Contains(policy.Name))
                    {
                        logger?.LogWarning(
                            "RLS policy {Policy} on {Schema}.{Table} will be DROPPED",
                            policy.Name,
                            desired.Schema,
                            desired.Name
                        );
                        yield return new DropRlsPolicyOperation(
                            desired.Schema,
                            desired.Name,
                            policy.Name
                        );
                    }
                }
            }

            // FORCE flip true -> false (issue #37, destructive).
            if (currentForced && !desiredForced)
            {
                logger?.LogWarning(
                    "FORCE RLS will be REMOVED on {Schema}.{Table}",
                    desired.Schema,
                    desired.Name
                );
                yield return new DisableForceRlsOperation(desired.Schema, desired.Name);
            }

            if (currentEnabled && !desiredEnabled)
            {
                logger?.LogWarning(
                    "RLS will be DISABLED on {Schema}.{Table}",
                    desired.Schema,
                    desired.Name
                );
                yield return new DisableRlsOperation(desired.Schema, desired.Name);
            }
        }
    }

    // Implements [RLS-DIFF]: unknown live predicates cannot establish equality.
    private static bool PredicateDrift(
        RlsPolicyDefinition currentPolicy,
        RlsPolicyDefinition policy,
        RlsPlatform platform
    ) =>
        !RlsPolicyPredicates.SameUsing(currentPolicy, policy, platform)
        || !RlsPolicyPredicates.SameWithCheck(currentPolicy, policy, platform);

    private static IEnumerable<SchemaOperation> CalculateForeignKeyDiff(
        TableDefinition current,
        TableDefinition desired,
        bool allowDestructive,
        ILogger? logger
    )
    {
        // Add new foreign keys
        foreach (var desiredFk in desired.ForeignKeys)
        {
            if (!current.ForeignKeys.Any(fk => ForeignKeysMatch(fk, desiredFk)))
            {
                logger?.LogDebug(
                    "Foreign key {FkName} on {Schema}.{Table} not found, will add",
                    desiredFk.Name,
                    desired.Schema,
                    desired.Name
                );
                yield return new AddForeignKeyOperation(desired.Schema, desired.Name, desiredFk);
            }
        }

        // Drop removed foreign keys (only if destructive allowed)
        if (allowDestructive)
        {
            foreach (var currentFk in current.ForeignKeys)
            {
                if (
                    currentFk.Name is not null
                    && !desired.ForeignKeys.Any(fk => ForeignKeysMatch(currentFk, fk))
                )
                {
                    logger?.LogDebug("Foreign key {FkName} will be dropped", currentFk.Name);
                    yield return new DropForeignKeyOperation(
                        current.Schema,
                        current.Name,
                        currentFk.Name
                    );
                }
            }
        }
    }

    private static IEnumerable<SchemaOperation> CalculateCheckConstraintDiff(
        TableDefinition current,
        TableDefinition desired,
        ILogger? logger
    )
    {
        var currentByName = CurrentCheckConstraints(current)
            .ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);

        foreach (var desiredCheck in desired.CheckConstraints)
        {
            foreach (
                var op in CompareNamedCheckConstraint(
                    name: desiredCheck.Name,
                    desiredExpression: desiredCheck.Expression,
                    desiredSchema: desired.Schema,
                    desiredTable: desired.Name,
                    currentByName: currentByName,
                    desiredCheck: desiredCheck,
                    logger: logger
                )
            )
            {
                yield return op;
            }
        }

        var currentColumnNames = current
            .Columns.Select(c => c.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var desiredColumn in desired.Columns)
        {
            // A new column's CHECK is created inline by its AddColumnOperation;
            // emitting ADD CONSTRAINT as well fails on the duplicate name (#103).
            if (
                desiredColumn.CheckConstraint is null
                || !currentColumnNames.Contains(desiredColumn.Name)
            )
            {
                continue;
            }

            // Implements [MIG-PG-NAMED-COLUMN-CHECK-CONSTRAINT].
            var name = SchemaConstraintNames.ColumnCheck(desired.Name, desiredColumn);
            var desiredCheck = new CheckConstraintDefinition
            {
                Name = name,
                Expression = desiredColumn.CheckConstraint,
            };
            foreach (
                var op in CompareNamedCheckConstraint(
                    name: name,
                    desiredExpression: desiredColumn.CheckConstraint,
                    desiredSchema: desired.Schema,
                    desiredTable: desired.Name,
                    currentByName: currentByName,
                    desiredCheck: desiredCheck,
                    logger: logger
                )
            )
            {
                yield return op;
            }
        }
    }

    // Implements [MIG-CHECK-CONSTRAINT-EXPRESSION-DRIFT] (#57): if the desired
    // and live constraints share a name but differ in expression, emit a
    // drop+add pair so the live constraint is replaced. If absent, just add.
    private static IEnumerable<SchemaOperation> CompareNamedCheckConstraint(
        string name,
        string desiredExpression,
        string desiredSchema,
        string desiredTable,
        Dictionary<string, CheckConstraintDefinition> currentByName,
        CheckConstraintDefinition desiredCheck,
        ILogger? logger
    )
    {
        if (currentByName.TryGetValue(name, out var existing))
        {
            if (SameCheckExpression(existing.Expression, desiredExpression))
            {
                yield break;
            }
            logger?.LogDebug(
                "Check constraint {CheckName} on {Schema}.{Table} expression drifted, will replace",
                name,
                desiredSchema,
                desiredTable
            );
            yield return new DropCheckConstraintOperation(desiredSchema, desiredTable, name);
            yield return new AddCheckConstraintOperation(desiredSchema, desiredTable, desiredCheck);
            yield break;
        }

        logger?.LogDebug(
            "Check constraint {CheckName} on {Schema}.{Table} not found, will add",
            name,
            desiredSchema,
            desiredTable
        );
        yield return new AddCheckConstraintOperation(desiredSchema, desiredTable, desiredCheck);
    }

    private static IEnumerable<CheckConstraintDefinition> CurrentCheckConstraints(
        TableDefinition table
    )
    {
        foreach (var tableCheck in table.CheckConstraints)
        {
            yield return tableCheck;
        }
        foreach (var column in table.Columns)
        {
            if (column.CheckConstraint is null)
            {
                continue;
            }
            yield return new CheckConstraintDefinition
            {
                Name = SchemaConstraintNames.ColumnCheck(table.Name, column),
                Expression = column.CheckConstraint,
            };
        }
    }

    // Whitespace-insensitive comparison so trivial reformatting in the YAML
    // doesn't produce spurious replace operations on every run.
    private static bool SameCheckExpression(string actual, string expected) =>
        string.Equals(
            NormalizeWhitespace(actual),
            NormalizeWhitespace(expected),
            StringComparison.Ordinal
        );

    private static string NormalizeWhitespace(string value) =>
        new(value.Where(c => !char.IsWhiteSpace(c)).ToArray());

    // Implements [MIG-VERIFY-SHARED-OBJECT-MATCHING]: the platform-independent
    // unique-constraint names a table's constraints resolve to.
    private static HashSet<string> UniqueConstraintNames(TableDefinition table) =>
        table
            .UniqueConstraints.Select(uc => UniqueConstraintName(table.Name, uc))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static IEnumerable<SchemaOperation> CalculateUniqueConstraintDiff(
        TableDefinition current,
        TableDefinition desired,
        bool allowDestructive,
        ILogger? logger
    )
    {
        var currentNames = UniqueConstraintNames(table: current);

        foreach (var desiredUnique in desired.UniqueConstraints)
        {
            var name = UniqueConstraintName(desired.Name, desiredUnique);
            if (currentNames.Contains(name))
            {
                continue;
            }

            // Implements [MIG-PG-UNIQUE-CONSTRAINT-INSPECTION].
            logger?.LogDebug(
                "Unique constraint {UniqueName} on {Schema}.{Table} not found, will add",
                name,
                desired.Schema,
                desired.Name
            );
            yield return new AddUniqueConstraintOperation(
                desired.Schema,
                desired.Name,
                desiredUnique
            );
        }

        if (!allowDestructive)
        {
            yield break;
        }

        var desiredNames = UniqueConstraintNames(table: desired);

        foreach (var currentUnique in current.UniqueConstraints)
        {
            var name = UniqueConstraintName(current.Name, currentUnique);
            if (desiredNames.Contains(name))
            {
                continue;
            }

            logger?.LogDebug("Unique constraint {UniqueName} will be dropped", name);
            // Implements [MIG-PG-CONSTRAINT-BACKED-INDEX-DROP].
            yield return new DropIndexOperation(current.Schema, current.Name, name);
        }
    }

    private static string UniqueConstraintName(
        string tableName,
        UniqueConstraintDefinition uniqueConstraint
    )
    {
        if (!string.IsNullOrWhiteSpace(uniqueConstraint.Name))
        {
            return uniqueConstraint.Name;
        }

        return $"UQ_{tableName}_{string.Join("_", uniqueConstraint.Columns)}";
    }
}
