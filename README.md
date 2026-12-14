<img width="1066" height="1258" alt="image" src="https://github.com/user-attachments/assets/f0751b2d-ac8f-45db-9c07-984849e43615" /># QueryAssist
QueryAssist helps with two SQL workflows:

- `POST /analyze-query` explains the impact of an existing SQL change statement.
- `POST /generate-query` accepts a plain-English requirement, inspects schema/lookups on its own, and returns one SQL statement.


# How `POST /analyze-sp` works

![Flow of the POST /analyze-sp endpoint](analyze-sp-flow.svg)

Code: `Controllers/QueryController.cs`, `Services/Utilities/SpParser.cs`, `Services/AiAgentService.cs`.

1. **Validate.** `spText` must not be empty and `usageLevel` must be 1–100 (runs per minute). Otherwise the endpoint returns 400.
2. **Parse.** `SpParser` runs two regexes. One collects every name after `FROM`/`JOIN` as a table. The other collects the text after each `WHERE` as a filter.
3. **Look up the schema.** `Indexes_with_Tables.json` (about 1.8 MB, 715 tables with columns and indexes) is read from disk on every request. A table is kept when a parsed table name ends with its name, so `dbo.StaffAccount` matches `StaffAccount`.
4. **Build the prompt.** One user message holds the analysis rules (seek vs scan, missing indexes, load), the usage level, the matched schema JSON, the filters and the full SP text.
5. **Call Gemini.** One `generateContent` call at temperature 0.2, using the model set in `Gemini:Model`.
6. **Clean up and return.** Markdown is stripped from the answer and the endpoint returns `{ analysis, extractedTables, extractedFilters }`.

## Retrieval: no vector or semantic search

The app does no vector search, no embeddings and no semantic retrieval. Retrieval is regex parsing plus a table-name match against a static JSON file. The `Embedding` section in `appsettings.json` is not read by any code. The SQL connection string isn't used either.

## Known issues

- **`RowCount` is missing from `Indexes_with_Tables.json`.** The prompt tells Gemini to judge scans by row count, so it has to guess table sizes. Re-run `Sql/Export_Indexes_with_Tables.sql` and save the result over the file.
- **Names in square brackets don't match.** `[dbo].[AccessAudit]` ends in `]`, so the suffix check fails and Gemini gets no schema for that table.
- **The first `WHERE` swallows the rest of the procedure.** The `;` and `--` stop markers sit inside `\b` and never match, so the first filter runs to the end of the SP and later filters are lost.
- **Only `FROM`/`JOIN` tables are found.** Tables after `UPDATE`, `INSERT INTO` and `MERGE` are missed.
- **The suffix match can pull in extra tables.** 122 of the 694 table names are the end of a longer table name, so a short table can come along whenever an SP uses the longer one.
- **The `run_sql` tool is declared but nothing handles it.** If Gemini calls it, the reply has no text and the endpoint returns 500.
- **Secrets are stored in plain text in `appsettings.json`** (Gemini API key, database password). User-secrets or environment variables would be safer.
