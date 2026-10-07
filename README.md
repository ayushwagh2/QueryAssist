# QueryAssist
QueryAssist analyzes stored procedures for performance:

- `POST /analyze-sp` takes `{ "spText": "...", "usageLevel": 1-100 }`, extracts the tables and WHERE filters from the SP, looks up those tables (with their indexes) in `Indexes_with_Tables.json`, and asks Gemini for index/performance recommendations at the given executions-per-minute.

Configuration: `Gemini:ApiKey`, `Gemini:Model` and `Gemini:BaseUrl` in `appsettings.json`.
