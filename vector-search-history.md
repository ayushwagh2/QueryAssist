# How QueryAssist used vector search (July–October 2026)

QueryAssist had semantic (vector) search from **2 July 2026** to **7 October 2026**. It was removed in commit `3ae359d`, "Strip project down to the /analyze-sp route only". This page explains how it worked, using the last full version of the code (commit `1603f90`).

## In short

There was no vector database. The search was hand-written C#:

| Part | How it was done |
|---|---|
| Making vectors | Gemini `embedContent` API with `gemini-embedding-001` (`Services/EmbeddingService.cs`) |
| Storing vectors | JSON files in the project folder, plus an in-memory cache for the schema index |
| Comparing vectors | A `CosineSimilarity` method in `EmbeddingService.cs` |
| Searching | Compare the question with every stored vector, one by one (brute force) |

The goal is stated in commit `fb64c56`: send only the relevant stored procedure to the LLM instead of everything, which cut token use about 100-fold.

## Timeline

| Date | Commit | Change |
|---|---|---|
| 2 Jul 2026 | `8410c0b` | Embeddings for stored procedures (queue, background worker, `StoredProcedures.json`) |
| 2 Jul 2026 | `fb64c56` | `/explain-sp`: find the matching SP by similarity and explain it |
| 3 Jul 2026 | `a84947c` | Same approach for tables and functions, plus a web UI |
| 6 Jul 2026 | `ad50a03` | `/ask` orchestrator with tools; relationship embeddings |
| 23 Jul 2026 | `1603f90` | `/analyze-sp` added, using regex parsing and `Indexes_with_Tables.json` instead of vectors |
| 7 Oct 2026 | `3ae359d` | All embedding code and JSON stores deleted |

## Stored procedure search

![How QueryAssist used to do vector search over stored procedures](old-sp-vector-search.svg)

### Building the index

1. **Export.** `SQLQuery1TOGetSP_andtbels_inJson.sql` read every procedure's name and definition from `sys.procedures` and `sys.sql_modules`. The same script also exported tables and functions.
2. **Queue.** `POST /queue-sps` accepted either a JSON list of `{ name, text }` or the raw tab-separated output copied from SSMS. Each SP went into an in-memory queue (`SpEmbeddingQueue`) and the endpoint returned 202 straight away.
3. **Embed.** `SpEmbeddingBackgroundWorker` took one SP at a time and sent its full text to Gemini `embedContent`, which returned a vector of 3,072 numbers.
4. **Save.** The worker read `StoredProcedures.json`, replaced any entry with the same name, wrote the file back, and then waited 1 minute before the next SP to stay inside the API rate limit.

Each entry in the file looked like this:

```json
{ "Name": "GetEntireGroupHirearchy", "Text": "CREATE PROCEDURE ...", "Embedding": [0.012, -0.034, ...], "CreatedAt": "2026-07-02T..." }
```

### Answering a question

1. `POST /explain-sp` (or the ExplainStoredProcedure tool inside `/ask`) received a plain-English question.
2. The question was embedded with the same Gemini model.
3. The code read the whole of `StoredProcedures.json` and computed the cosine similarity between the question and every SP vector.
4. It kept the single highest-scoring SP. There was no minimum score.
5. Only that SP's name and text were sent to Gemini with a prompt asking it to explain the procedure.

Example from the commit message: a question matched `GetEntireGroupHirearchy` with a similarity score of 0.747.

## The other stores

Tables, functions and relationships worked the same way, each with its own endpoint, queue, background worker and JSON file:

| Store | Queue endpoint | Searched by | Items | Size |
|---|---|---|---|---|
| `StoredProcedures.json` | `/queue-sps` | `/explain-sp`, ExplainStoredProcedure tool | 69 | 4.5 MB |
| `Tables.json` | `/queue-tables` | `/explain-table`, ExplainTable tool | 737 | 45 MB |
| `Functions.json` | `/queue-functions` | ExplainFunction tool | 249 | 15.6 MB |
| `Relationships.json` | `/queue-relationships` | FindRelationships tool | 64 | 3.9 MB |

Every item stored a 3,072-number vector. Relationships were embedded as generated sentences, for example: *Relationship FK_x: Table dbo.A column BID references Table dbo.B column BID (On Delete: …, On Update: …).*

### The `/ask` orchestrator

From commit `ad50a03`, `/ask` (`Services/AskOrchestratorService.cs`) gave Gemini a list of tools: ExplainStoredProcedure, ExplainTable, ExplainFunction, FindRelationships and GenerateSql. Gemini chose which tools to call, the tools ran in parallel, and a second Gemini call combined their results into one answer. Each Explain tool used the closest-match search described above on its own JSON file. A separate `/route-question` endpoint asked Gemini which stores a question needed.

## The live schema index

`Services/SchemaEmbeddingService.cs` was a second, separate vector index used for answering questions in `AiAgentService.AskQuestionAsync`. It worked from the live database instead of JSON exports:

1. **Read the schema** from `INFORMATION_SCHEMA.TABLES` and `INFORMATION_SCHEMA.COLUMNS` through `SqlExecutorService` (Dapper + Microsoft.Data.SqlClient, using the `ConnectionStrings` entry in `appsettings.json`).
2. **Make entries:** one per table, one per column, and one per guessed relationship (a column ending in `ID` whose prefix is the name of a table).
3. **Describe each entry** as a sentence with hand-written synonym hints. A table with `payment`, `invoice` or `fee` in its name got "payment, billing, financial records"; a column with `email` in its name got "email address", and so on. These sentences were what got embedded.
4. **Cache** the vectors in memory and on disk at `%TEMP%\QueryAssist\EmbeddingCache\schema_embeddings.json`. They were rebuilt when the cache was older than `CacheRefreshInterval` (1 hour) or when a `CHECKSUM_AGG` over `INFORMATION_SCHEMA.COLUMNS` showed the schema had changed. The index was built on the first request, not at startup.
5. **Search:**
   - Embed the question. Question vectors were cached for 30 minutes, up to 100 of them.
   - Compute cosine similarity against every entry and drop anything below `MinSimilarityThreshold` (0.3).
   - Take the top 5 tables and add 0.05 to the scores of their columns.
   - Return the top `MaxSchemaResults` (10) entries as context for the LLM.

## How `/analyze-sp` relates to this

`/analyze-sp` never used vectors. When it was added in `1603f90` it already used regex parsing (`SpParser`) and a table-name lookup in `Indexes_with_Tables.json`, and that method is unchanged today. These parts of the current project are left over from the vector code:

- the `Embedding` section in `appsettings.json` (nothing reads it any more)
- the `ConnectionStrings` entry (nothing uses it any more)

## Things to fix if it comes back

- **The vectors were four times larger than configured.** `EmbeddingDimension: 768` was never sent to the API, so Gemini returned its default of 3,072 numbers. Sending `outputDimensionality: 768` in the request would make every store a quarter of the size.
- **Every search re-read the whole JSON file**, including the 45 MB `Tables.json`, then compared the question with every item. Loading each store once at startup and keeping it in memory would make searches much faster.
- **`/explain-sp` always returned a "best" SP, even a poor match.** There was no minimum score, so a question about a procedure that wasn't indexed still got the closest one. A threshold, or returning the top few with their scores, would help.
- **Test and backup procedures were indexed** (for example `abcd_Test` and `bkp_spSearchApplication_19Feb2024`). They can outrank the real procedure. Filtering them out before queuing would avoid that.
- **Writes rewrote the whole file.** Each new embedding read, changed and rewrote the full JSON file, which gets slower as the store grows.

## Looking at the old code

The full history is in the local git repository. For example:

```bash
# list the files in the last version that had vector search
git ls-tree -r --name-only 1603f90

# read one file from that version
git show 1603f90:Services/EmbeddingService.cs
git show 1603f90:Services/SchemaEmbeddingService.cs

# see everything that was removed
git show --stat 3ae359d
```

Key files in `1603f90`:

| File | Role |
|---|---|
| `Services/EmbeddingService.cs` | Calls Gemini `embedContent`; cosine similarity |
| `Services/SchemaEmbeddingService.cs` | Live schema index, caching and search |
| `Services/SpEmbeddingQueue.cs`, `Services/SpEmbeddingBackgroundWorker.cs` | SP queue and embedding worker (same pattern for Table, Function and Relationship) |
| `Services/Tools/*.cs` | Tools used by `/ask`, each doing its own similarity search |
| `Services/AskOrchestratorService.cs` | `/ask` tool orchestration |
| `Services/SqlExecutorService.cs`, `Services/Utilities/SqlSafety.cs` | Running read-only SQL against the database |
| `Options/EmbeddingOptions.cs` | Embedding settings (model, dimension, threshold, cache interval) |
| `SQLQuery1TOGetSP_andtbels_inJson.sql` | Export script for SPs, tables and functions |
