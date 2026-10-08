-- Exports the schema used by POST /analyze-sp into Indexes_with_Tables.json.
-- Run against the target database (e.g. in SSMS), then save the single JSON result
-- over Indexes_with_Tables.json in the project root.
--
-- Per table: name, schema, approximate row count, columns, and indexes
-- (key columns in order + included columns).
-- RowCount comes from sys.partitions (heap or clustered index), so it is the
-- metadata row count, not an exact COUNT(*), and needs no table scans.

SELECT
    t.name AS TableName,
    s.name AS SchemaName,

    (
        SELECT SUM(p.rows)
        FROM sys.partitions p
        WHERE p.object_id = t.object_id
          AND p.index_id IN (0, 1)
    ) AS [RowCount],

    (
        SELECT
            c.name AS ColumnName,
            ty.name AS DataType,
            c.max_length,
            c.precision,
            c.scale,
            c.is_nullable
        FROM sys.columns c
        JOIN sys.types ty
            ON c.user_type_id = ty.user_type_id
        WHERE c.object_id = t.object_id
        ORDER BY c.column_id
        FOR JSON PATH
    ) AS Columns,

    (
        SELECT
            i.name AS IndexName,
            i.type_desc AS IndexType,
            i.is_primary_key,
            i.is_unique,

            (
                SELECT
                    col.name AS ColumnName,
                    ic.key_ordinal,
                    ic.is_descending_key
                FROM sys.index_columns ic
                JOIN sys.columns col
                    ON ic.object_id = col.object_id
                   AND ic.column_id = col.column_id
                WHERE ic.object_id = i.object_id
                  AND ic.index_id = i.index_id
                  AND ic.is_included_column = 0
                ORDER BY ic.key_ordinal
                FOR JSON PATH
            ) AS KeyColumns,

            (
                SELECT
                    col.name AS ColumnName
                FROM sys.index_columns ic
                JOIN sys.columns col
                    ON ic.object_id = col.object_id
                   AND ic.column_id = col.column_id
                WHERE ic.object_id = i.object_id
                  AND ic.index_id = i.index_id
                  AND ic.is_included_column = 1
                ORDER BY col.column_id
                FOR JSON PATH
            ) AS IncludedColumns

        FROM sys.indexes i
        WHERE i.object_id = t.object_id
          AND i.index_id > 0
        FOR JSON PATH
    ) AS Indexes

FROM sys.tables t
JOIN sys.schemas s
    ON t.schema_id = s.schema_id
ORDER BY s.name, t.name
FOR JSON PATH, ROOT('DatabaseSchema');
