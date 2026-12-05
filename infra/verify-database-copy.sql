SET NOCOUNT ON;
SET LOCK_TIMEOUT 10000;

SELECT s.name AS SchemaName, t.name AS TableName, c.column_id AS ColumnOrdinal,
       c.name AS ColumnName, ty.name AS TypeName, c.max_length, c.precision, c.scale,
       c.is_nullable, c.is_identity, c.is_computed, c.collation_name,
       dc.definition AS DefaultDefinition, cc.definition AS ComputedDefinition
FROM sys.tables AS t
JOIN sys.schemas AS s ON s.schema_id = t.schema_id
JOIN sys.columns AS c ON c.object_id = t.object_id
JOIN sys.types AS ty ON ty.user_type_id = c.user_type_id
LEFT JOIN sys.default_constraints AS dc ON dc.object_id = c.default_object_id
LEFT JOIN sys.computed_columns AS cc ON cc.object_id = c.object_id AND cc.column_id = c.column_id
WHERE t.is_ms_shipped = 0
ORDER BY s.name, t.name, c.column_id;

SELECT s.name AS SchemaName, t.name AS TableName, i.name AS IndexName,
       i.is_unique, i.is_primary_key, i.is_unique_constraint, i.filter_definition,
       ic.index_column_id, c.name AS ColumnName, ic.is_descending_key, ic.is_included_column
FROM sys.tables AS t
JOIN sys.schemas AS s ON s.schema_id = t.schema_id
JOIN sys.indexes AS i ON i.object_id = t.object_id
JOIN sys.index_columns AS ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
JOIN sys.columns AS c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
WHERE t.is_ms_shipped = 0
ORDER BY s.name, t.name, i.name, ic.index_column_id;

SELECT OBJECT_SCHEMA_NAME(parent_object_id) AS SchemaName,
       OBJECT_NAME(parent_object_id) AS TableName, name, definition,
       is_disabled, is_not_trusted
FROM sys.check_constraints
ORDER BY SchemaName, TableName, name;

SELECT OBJECT_SCHEMA_NAME(fk.parent_object_id) AS SchemaName,
       OBJECT_NAME(fk.parent_object_id) AS TableName, fk.name,
       fkc.constraint_column_id, pc.name AS ColumnName,
       OBJECT_SCHEMA_NAME(fk.referenced_object_id) AS ReferencedSchema,
       OBJECT_NAME(fk.referenced_object_id) AS ReferencedTable, rc.name AS ReferencedColumn,
       fk.delete_referential_action_desc, fk.update_referential_action_desc,
       fk.is_disabled, fk.is_not_trusted
FROM sys.foreign_keys AS fk
JOIN sys.foreign_key_columns AS fkc ON fkc.constraint_object_id = fk.object_id
JOIN sys.columns AS pc ON pc.object_id = fkc.parent_object_id AND pc.column_id = fkc.parent_column_id
JOIN sys.columns AS rc ON rc.object_id = fkc.referenced_object_id AND rc.column_id = fkc.referenced_column_id
ORDER BY SchemaName, TableName, fk.name, fkc.constraint_column_id;

DECLARE @CountSql nvarchar(max);
SELECT @CountSql = STRING_AGG(CONVERT(nvarchar(max),
    N'SELECT N' + QUOTENAME(s.name, '''') + N' AS SchemaName, N'
    + QUOTENAME(t.name, '''') + N' AS TableName, COUNT_BIG(*) AS RowCount FROM '
    + QUOTENAME(s.name) + N'.' + QUOTENAME(t.name)), N' UNION ALL ')
FROM sys.tables AS t
JOIN sys.schemas AS s ON s.schema_id = t.schema_id
WHERE t.is_ms_shipped = 0;
IF @CountSql IS NOT NULL
BEGIN
    SET @CountSql += N' ORDER BY SchemaName, TableName;';
    EXEC sys.sp_executesql @CountSql;
END;

SELECT MigrationId, ProductVersion
FROM dbo.__EFMigrationsHistory
ORDER BY MigrationId;

SELECT WatchedInstrumentId, COUNT_BIG(*) AS ObservationCount,
       MIN(ScheduledFor) AS FirstScheduledFor, MAX(ScheduledFor) AS LastScheduledFor,
       MAX(RetrievedAt) AS LastRetrievedAt
FROM dbo.PriceObservations
GROUP BY WatchedInstrumentId
ORDER BY WatchedInstrumentId;

SELECT Status, COUNT_BIG(*) AS IntentCount,
       SUM(CONVERT(bigint, CASE WHEN ClaimToken IS NOT NULL THEN 1 ELSE 0 END)) AS ClaimedCount,
       SUM(CONVERT(bigint, CASE WHEN ProviderOperationId IS NOT NULL THEN 1 ELSE 0 END)) AS ProviderOperationCount,
       MAX(ClaimedUntil) AS LastClaimExpiry, MAX(UpdatedAt) AS LastUpdatedAt
FROM dbo.NotificationIntents
GROUP BY Status
ORDER BY Status;

SELECT GenerationStatus, DeliveryStatus, COUNT_BIG(*) AS ReportCount,
       MAX(GenerationClaimedUntil) AS LastGenerationClaimExpiry,
       MAX(DeliveryClaimedUntil) AS LastDeliveryClaimExpiry, MAX(Cutoff) AS LastCutoff
FROM dbo.WeeklyReports
GROUP BY GenerationStatus, DeliveryStatus
ORDER BY GenerationStatus, DeliveryStatus;

SELECT name, type_desc, authentication_type_desc, default_schema_name
FROM sys.database_principals
WHERE principal_id > 4 AND is_fixed_role = 0
ORDER BY name;

SELECT r.name AS RoleName, m.name AS MemberName
FROM sys.database_role_members AS rm
JOIN sys.database_principals AS r ON r.principal_id = rm.role_principal_id
JOIN sys.database_principals AS m ON m.principal_id = rm.member_principal_id
ORDER BY r.name, m.name;

SELECT grantee.name AS GranteeName, p.class_desc, p.permission_name, p.state_desc,
       CASE WHEN p.class = 1 THEN OBJECT_SCHEMA_NAME(p.major_id) END AS ObjectSchema,
       CASE WHEN p.class = 1 THEN OBJECT_NAME(p.major_id) END AS ObjectName,
       CASE WHEN p.class = 1 AND p.minor_id > 0 THEN COL_NAME(p.major_id, p.minor_id) END AS ColumnName
FROM sys.database_permissions AS p
JOIN sys.database_principals AS grantee ON grantee.principal_id = p.grantee_principal_id
ORDER BY grantee.name, p.class_desc, ObjectSchema, ObjectName, ColumnName, p.permission_name;

SELECT SUSER_SNAME(owner_sid) AS DatabaseOwner
FROM sys.databases
WHERE name = DB_NAME();
