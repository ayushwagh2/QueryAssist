# QueryAssist
QueryAssist analyzes stored procedures for performance:

- `POST /analyze-sp` takes `{ "spText": "...", "usageLevel": 1-100 }`, extracts the tables and WHERE filters from the SP, looks up those tables (with their indexes) in `Indexes_with_Tables.json`, and asks Gemini for index/performance recommendations at the given executions-per-minute.

Configuration: `Gemini:ApiKey`, `Gemini:Model` and `Gemini:BaseUrl` in `appsettings.json`.

To refresh `Indexes_with_Tables.json` after schema changes, run `Sql/Export_Indexes_with_Tables.sql` against the database and save the JSON result over that file. Each table entry includes columns, indexes (key + included columns) and an approximate `RowCount`.
