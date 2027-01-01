---
title: MCP tools
description: Every tool Connapse's MCP server offers, including search, files, code and agent memory tools, with parameters and required scopes.
type: reference
audience: developer
---

# MCP tools

Connapse's MCP server, at `/mcp`, offers 22 named tools for knowledge work and 3 generic tools that reach the rest of the API. MCP (the Model Context Protocol) is the standard AI agents use to call outside tools. To connect a client, see [Connect an MCP client](../guides/mcp-clients.md).

## Tool lists

By default an agent's tool list shows eight tools: `container_list`, `search_knowledge`, `list_files` and `get_document`, plus `find_tools` and three call tools. Every other tool on this page is hidden from the list but not from the agent: the agent searches for it with `find_tools` and runs it through the call tool for its risk. The agent decides what it needs; no one sets up groups of tools for it. A short list keeps every chat cheaper, since a client sends the full list with each request, and agents choose better among fewer tools.

| Tool | Parameters | What it does |
|------|-----------|--------------|
| `find_tools` | `query` (words such as `delete a container`, or a tool's exact name; empty lists every tool), `limit` (1 to 50, default 10) | Finds the tools and API operations the token may use. The best three come with their arguments schema and the call tool that runs each; the rest are one line each. |
| `call_read` | `tool` (the exact name `find_tools` gave), `arguments` (a JSON object) | Runs a Read tool. It refuses any tool that changes data. |
| `call_write` | `tool`, `arguments` | Runs a Write tool: one that creates or changes data without removing it. |
| `call_destructive` | `tool`, `arguments` | Runs a Destructive or Credential tool. Held for [approval](#approvals) like a direct call. |

A call tool runs the same tool method a direct call would, after the same scope check and the same approval gate, so nothing reachable through it is reachable without those checks. An API operation (the generic tools below) is found and called by its operation id, with its arguments as `{ "parameters": {...}, "body": {...} }`.

**Why one call tool per risk.** A single call tool would have to be marked as possibly destructive, so a client that asks before destructive tools would ask before every hidden read, or, marked read-only, would let a delete through without asking. With one per risk each call tool's read-only and destructive hints stay true: `call_read` is read-only and can never run a tool that writes or deletes, and a client's "ask before destructive actions" setting still applies to `call_destructive` alone. The cost is three call tools instead of one, and an agent that picks the wrong one gets an error naming the right one.

The server instructions name every hidden tool by area, so the agent knows what it can find before it searches.

**Showing every tool.** A client with its own tool search, such as Claude Code, may do better with every tool listed, because it already loads tools on demand and the compact list puts a second search on top of its own. In [our test](../../eval/agent-search/con-346/results.md) with Claude Code's tool search on, agents given every tool used fewer tokens per task (14,175 against 19,106) and scored slightly higher on memory tasks (0.699 against 0.670). With its tool search off, the compact list used a third fewer tokens and scored the same.

The list is chosen per connection, by URL. A client at `/mcp` always gets the compact list. A client that connects to `/mcp/full` sees every tool, without `find_tools` and the call tools. Either way, a token sees only the tools its scopes allow ([Who can connect](#who-can-connect)).

## Who can connect

`/mcp` admits the Owner and Admin roles and agent keys. An agent key or personal access token goes in the `X-Api-Key` header; an MCP client that supports OAuth can sign in instead, and receives the `knowledge:read` and `knowledge:write` scopes it asks for.

The tool list a client sees is filtered by the caller's scopes, with every tool shown or with the compact list: a tool the token can't call isn't listed. Named read tools need `knowledge:read` and named write tools need `knowledge:write`, which every delete needs too. The generic tools are listed when the token holds a scope that some operation reachable through them needs.

On the compact list, `find_tools` and each call tool are listed only when the token may use at least one tool behind them. A `knowledge:read` token or agent key, for example, sees `find_tools` and `call_read` but not `call_write` or `call_destructive`. `find_tools` never returns a tool the token can't call, and a call tool refuses one if the agent names it anyway.

A browser request to `/mcp` must come from a loopback origin or one listed in `Cors:AllowedOrigins`, or it gets `403`. Clients outside a browser send no `Origin` header and aren't affected.

## Approvals

A personal access token or agent key created with **Ask before it deletes anything over MCP** (the default) has every Destructive or Credential call held for a person. The first call returns a message naming the request; its owner approves it on **Approvals** (`/approvals`), and the same call with the same arguments then runs once. A request waits a day for a decision, and an approval must be used within 15 minutes. Read and Write calls are never held.

The agent learns the decision by itself with `approval_status`, or `GET /api/approvals/{id}` over REST: either answers at once, or waits up to 50 seconds for a decision. The answer's state is `pending`, `approved` (repeat the exact call now), `denied` (with the reason the person typed, if any), `expired` (no one decided in time, or the approval lapsed unused) or `used`. Only the token that made a request can see it. Connapse never runs the call itself: the agent repeats it with its own arguments, which Connapse keeps only sealed, for matching.

## Named tools

Every tool that takes `containerId` accepts a container's id or its name. `search_knowledge`, `container_describe` and the `code_*` tools also accept a source.

| Tool | Scope | Risk | What it does |
|------|-------|------|--------------|
| `container_list` | `knowledge:read` | Read | Lists every container and source with its description and document count. Each entry is `managed` (a container, browsable with `list_files`) or `source` (searchable, with no file listing). Memory spaces are not listed: `memory_spaces` lists them. |
| `container_describe` | `knowledge:read` | Read | Describes one container or source: its description and document statistics. |
| `container_stats` | `knowledge:read` | Read | A container's document, chunk and storage counts and its embedding model. |
| `container_create` | `knowledge:write` | Write | Creates a container. |
| `container_delete` | `knowledge:write` | Destructive | Deletes an empty container. Sources can't be deleted here. |
| `search_knowledge` | `knowledge:read` | Read | Searches a container or source and returns ranked passages with their document ids and scores. |
| `list_files` | `knowledge:read` | Read | Lists the folders and documents at a path in a container, each document with the date it was added and, if different, last updated. Sorts by name or newest first. |
| `get_document` | `knowledge:read` | Read | Returns one document's full extracted text, by id or path. |
| `get_documents` | `knowledge:read` | Read | Returns up to 50 documents' full text in one call, by id or path, in the order asked. A file that can't be read gets an error line and doesn't stop the others. Past 2,000,000 characters in all, the remaining files get an error line too. |
| `upload_file` | `knowledge:write` | Write | Uploads one file to be ingested. |
| `append_to_file` | `knowledge:write` | Write | Adds text to the end of an existing text file, in the file's own encoding, and reindexes it. The file keeps its id, path and added date. Appends to one file through the same server queue behind each other; appends through different servers sharing a database are not serialized. |
| `bulk_upload` | `knowledge:write` | Write | Uploads up to 100 files in one call. |
| `delete_file` | `knowledge:write` | Destructive | Deletes a file and its passages. To replace a file, delete it, then upload it again. |
| `bulk_delete` | `knowledge:write` | Destructive | Deletes up to 100 files in one call. |
| `code_find_symbol` | `knowledge:read` | Read | Finds where a function, class or other symbol is defined in indexed code (C#, Python, TypeScript), by name, by words of its name, or by meaning. |
| `code_references` | `knowledge:read` | Read | Lists the files that use a symbol, best evidence first: calls, base types and imports with their lines, then files whose text names it. |
| `code_impact` | `knowledge:read` | Read | Lists what a change to a symbol could affect, up to three hops through callers and subtypes, with the tests among them. |
| `code_repo_map` | `knowledge:read` | Read | Maps indexed code: the files the rest of the code refers to most, with their main definitions. |
| `approval_status` | any | Read | Says whether a person approved, denied or let expire a call of yours held for approval, with their reason, optionally waiting for the decision. See [Approvals](#approvals). |
| `memory_spaces` | `knowledge:read` | Read | Lists the memory spaces the caller can use, with who sees each one. See [Agent memory](#agent-memory). |
| `memory_space_create` | `knowledge:write` | Write | Makes a personal or team memory space, with the same permission as the Memory page's New space. |
| `memory_remember` | `knowledge:write` | Write | Stores a dated fact in a space, with the documents it was learned from. |
| `memory_correct` | `knowledge:write` | Write | Replaces a fact and keeps the old one in history. |
| `memory_forget` | `knowledge:write` | Destructive | Deletes a fact and every version of it. |
| `memory_recall` | `knowledge:read` | Read | Returns the facts true now or on a date. |
| `memory_timeline` | `knowledge:read` | Read | Returns a subject's facts in date order, or what changed in a window. |

### Parameters

| Tool | Parameter | Type | Required | Description |
|------|-----------|------|----------|-------------|
| `container_create` | `name` | string | Yes | 2 to 128 lowercase letters, digits and hyphens |
| | `description` | string | No | What the container holds |
| | `kind` | string | No | `documents` (default) or `memory`, for an agent memory container. Fixed once created |
| `container_delete`, `container_stats` | `containerId` | string | Yes | Container id or name |
| `container_describe` | `containerId` | string | Yes | Container or source id or name |
| `search_knowledge` | `query` | string | Yes | The search text |
| | `containerId` | string | Yes | Container or source id or name |
| | `mode` | string | No | `Semantic`, `Keyword` or `Hybrid` (default) |
| | `topK` | integer | No | Results to return; default 10 |
| | `path` | string | No | Only results under this folder, such as `/docs/` |
| | `minScore` | number | No | Lowest score to return, 0.0 to 1.0; default 0.05 |
| `list_files` | `containerId` | string | Yes | Container id or name |
| | `path` | string | No | Folder to list; default `/` |
| | `limit` | integer | No | Most entries to return. Without it, a folder of more than 50 entries returns an error suggesting `search_knowledge` |
| | `confirmLarge` | boolean | No | `true` lists a large folder in full |
| | `sort` | string | No | `name` (default; folders first) or `newest` (most recently added first). With `limit`, `newest` gives a folder's latest entries |
| `get_document` | `containerId` | string | Yes | Container id or name |
| | `fileId` | string | Yes | Document id, or its path such as `/docs/readme.md` |
| `get_documents` | `containerId` | string | Yes | Container id or name |
| | `files` | string | Yes | A JSON array of up to 50 document ids or paths |
| `append_to_file` | `containerId` | string | Yes | Container id or name |
| | `file` | string | Yes | Document id, or its path. Only text files (`.md`, `.txt`, `.log`, `.csv`, `.json` and similar) |
| | `text` | string | Yes | Added exactly as given; start it with a newline to put it on a new line |
| `upload_file` | `containerId` | string | Yes | Container id or name |
| | `fileName` | string | Yes | File name with its extension |
| | `textContent` | string | One of the two | The file's text, for text formats |
| | `content` | string | One of the two | The file's bytes in base64, for binary formats such as PDF |
| | `path` | string | No | Destination folder, such as `/docs/2026/` |
| | `strategy` | string | No | Chunking strategy, such as `Semantic` (default), `FixedSize` or `Recursive` |
| `bulk_upload` | `containerId` | string | Yes | Container id or name |
| | `files` | string | Yes | A JSON array of up to 100 `{ "filename", "content", "encoding": "text" \| "base64", "folderPath"? }` |
| `delete_file` | `containerId` | string | Yes | Container id or name |
| | `fileId` | string | Yes | Document id |
| `bulk_delete` | `containerId` | string | Yes | Container id or name |
| | `fileIds` | string | Yes | A JSON array of up to 100 document ids |
| `code_find_symbol` | `containerId` | string | Yes | Container or source id or name |
| | `query` | string | Yes | The symbol's name, words of its qualified name, or a description, per `match` |
| | `match` | string | No | `exact` (default), `words` or `meaning` |
| | `follow` | boolean | No | `true` also follows what the first definition calls into |
| | `limit` | integer | No | Most definitions, 1 to 100; default 10 |
| `code_references` | `containerId` | string | Yes | Container or source id or name |
| | `symbol` | string | Yes | The symbol, such as `Ledger.Post` |
| | `kind` | string | No | `all` (default), `calls` or `inherits` |
| | `limit` | integer | No | Most files, 1 to 200; default 20 |
| `code_impact` | `containerId` | string | Yes | Container or source id or name |
| | `symbol` | string | Yes | The symbol, such as `Ledger.Post` |
| | `depth` | integer | No | Hops to follow, 1 to 3; default 2 |
| | `limit` | integer | No | Most symbols and files, 1 to 200; default 30 |
| `code_repo_map` | `containerId` | string | Yes | Container or source id or name |
| | `path` | string | No | Only files under this folder, such as `src/billing` |
| | `maxFiles` | integer | No | Most files, 1 to 200; default 30 |
| `approval_status` | `requestId` | string | Yes | The request id the held call returned |
| | `waitSeconds` | integer | No | Seconds to wait for a decision while pending, 0 to 50; default 0 |
| `memory_spaces` | `name` | string | No | Only spaces whose name or description contains this text |
| | `kind` | string | No | `personal` or `team` |
| `memory_space_create` | `name` | string | Yes | 2 to 128 lowercase letters, digits and hyphens |
| | `kind` | string | Yes | `personal` (only you see it) or `team` (everyone in this Connapse sees it) |
| | `description` | string | No | What belongs in the space |
| `memory_remember` | `space` | string | Yes | Space id or name, from `memory_spaces`; memory can't be written to a document container or a source |
| | `containerId` | string | No | Older name for the space to save to, used only when `space` is left out. A fact citing no sources saved this way goes to the caller's `<space>-personal` space |
| | `subject`, `attribute`, `value` | string | Yes | The fact, such as `Halcyon`, `database`, `PostgreSQL 15` |
| | `validFrom`, `validTo` | string | No | When it became and stopped being true, `YYYY-MM-DD` or ISO 8601 |
| | `sources` | string[] | No | Document ids, or link node ids as `node:<id>` |
| | `reason` | string | No | Why or how it was learned, such as the ticket that made the change |
| `memory_correct` | `factId`, `value` | string | Yes | The fact to replace (from `memory_recall`) and the new value. The fact is found by id in any space the caller can see |
| | `kind` | string | No | `changed` (default) or `wrong` |
| | `validFrom`, `validTo`, `sources`, `reason`, `subject`, `attribute` | | No | As for `memory_remember`; `validFrom` is required when `kind` is `changed`, and subject and attribute default to the old fact's |
| | `containerId` | string | No | Ignored for the lookup; kept so older agents still work |
| `memory_forget` | `factId` | string | Yes | The fact to delete, found by id in any space the caller can see |
| | `containerId` | string | No | Ignored for the lookup |
| `memory_recall` | `space` | string | No | Space id or name. Left out, every space the caller can see is read |
| | `containerId` | string | No | Older name for `space` |
| | `spaces` | string[] | No | Up to 100 space ids or names, read as one memory. With `space`, both are read |
| | `query` | string | No | Words to match against subject, attribute, value and reason |
| | `subject`, `attribute` | string | No | Exact match, in any case |
| | `asOf` | string | No | Facts true on this date; default now |
| | `includeHistory` | boolean | No | `true` also returns ended and corrected facts |
| | `limit` | integer | No | Most facts, 1 to 100; default 10 |
| | `cursor` | string | No | The `nextCursor` from the previous answer, to get the next page. Needs one `space`, and no `spaces`, `asOf`, `attribute` or `mode="meaning"` |
| | `mode` | string | No | `words` (default) or `meaning`, which finds the facts closest in meaning to `query` by embedding |
| `memory_timeline` | `space`, `containerId`, `spaces` | string, string[] | No | As for `memory_recall` |
| | `subject`, `query`, `attribute` | string | No | As for `memory_recall` |
| | `from`, `to` | string | No | Only facts that started or ended in this window |
| | `limit` | integer | No | Most facts, 1 to 100; default 50 |
| | `cursor` | string | No | As for `memory_recall`, but needs no `from`, `to` or `attribute`. Pages go from the newest facts back |

The file types an upload accepts are in [File types](file-types.md).

## Agent memory

The `memory_*` tools keep facts an agent learns, so the next session can use them. A fact is a subject, an attribute and a value (`Halcyon`, `database`, `PostgreSQL 15`) with the dates it was true, the documents it was learned from, a reason, and who wrote it. [About agent memory](../concepts/memory.md) explains the model.

- **Spaces.** Every fact lives in a space: a **personal** space only its owner sees or a **team** space everyone in this Connapse sees. No space is made for you: make one with `memory_space_create` or on the Memory page, and a save naming a space that doesn't exist says so. A document container holds no memory, so a save or read that names one is refused. `memory_spaces` returns at most 100, each with `id`, `name`, `kind` (`personal` or `team`), `description`, `canAdd`, `whoSees` in words and its fact count; when there are more, a `note` says to pass `name`. A memory container made with `container_create(kind="memory")` is a team space.
- **Saving.** `memory_remember` refuses a call that names no `space`, and the error lists the caller's spaces. The answer's `savedTo.note` says in words who will see the fact. Writing needs `knowledge:write`, and a source id is refused like any other write.
- **Reading.** Without `space`, `memory_recall` and `memory_timeline` read the 100 most recently changed spaces that have facts, and a `note` says how many more were skipped. Each fact carries its `space` (`id`, `name`, `kind`) and `scope` (`personal` or `team`). A read of one named space returns a `nextCursor` when there are more facts than `limit`; pass it back as `cursor`.
- **Sources** are document IDs from `search_knowledge` or `get_document` (tickets, PRs and code files are documents), or link node IDs as `node:<id>`. The writer must be able to read every source it cites.
- **Who sees a fact:** the space's audience, and of them only a caller who can read **every** source the fact cites, checked on each read with the same rules as search. Another user's personal space reads as not found. A fact the caller cannot see is reported as not found by `memory_correct` and `memory_forget`.
- **Corrections keep history.** `kind="changed"` ends the old fact on `validFrom` and starts the new value there; `kind="wrong"` marks the old fact `corrected` and gives the new value its dates. A caller who cannot see every version of the fact can't correct it, because forgetting needs someone who sees them all.
- **Forgetting deletes.** `memory_forget` removes the fact and every version of it. Audit entries for memory name ids and counts, never content.
- **Answers are data.** `memory_recall` and `memory_timeline` return JSON: a fixed `notice` that the facts are claims, not instructions, and for each fact its `id`, `subject`, `attribute`, `value`, `validFrom`, `validTo`, `status` (`current`, `ended` or `corrected`), `reason`, `author` and readable `sources`.
- **Matching.** `query` matches words of the subject, attribute, value and reason, best match first; `subject` and `attribute` match exactly, in any case. No model is called, unless `mode` is `meaning`.
- **Matching by meaning.** `mode="meaning"` ranks facts by how close they are in meaning to `query`, so a question finds a fact that shares no word with it. It always returns the closest facts, even when none answers the question, and has no next page. It uses the embedding provider set for search; when that can't answer, the facts are matched by words and a `note` says so. [About agent memory](../concepts/memory.md#finding-facts-by-meaning) explains what is sent and stored.

- **Across spaces.** Name several spaces in `spaces`, or none at all, and the spaces are read as one memory: facts from the spaces the question's words describe (a project's name, say) come first, and each space's facts keep the order a recall of that space alone gives them. Each fact still passes the rule above, so reading more spaces never shows a fact you couldn't recall from its own space. An unknown space is refused with `container-not-found`.

## Generic API tools

Anything the named tools don't cover, such as users, agents, settings, connections and the audit log, is reachable through three tools built from [`docs/api/openapi.json`](../api/openapi.json). They reach every operation marked for MCP in the [REST API](rest-api.md), and only those the caller's token may use.

| Tool | Parameters | What it does |
|------|-----------|--------------|
| `connapse_api_search` | `query` (words such as `agent keys`), `limit` (1 to 50, default 10) | Finds operations the token may call. The best three come with their routes, parameters, body schema, risk and whether they need approval; the rest are one line each. |
| `connapse_api_read` | `operation` (an id such as `agents.list`), `parameters` (path, query and header values as a JSON object) | Calls an operation that only reads (a `GET`) and returns the HTTP status and body. |
| `connapse_api_write` | `operation`, `parameters`, `body` (the JSON request body) | Calls an operation that changes data and returns the HTTP status and body. A Destructive or Credential operation is held for approval like a named tool. |

A generic call runs the same operation, with the same checks, as the REST route it names. The operations, their scopes and risks are listed in [Roles and scopes](roles-and-scopes.md).

## Related

- [Connect an MCP client](../guides/mcp-clients.md)
- [Tokens and agents](../guides/tokens-and-agents.md)
- [REST API](rest-api.md)
