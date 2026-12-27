# TempHire server (.NET + Breeze + EF Core)

The server of **TempHire**, a reference implementation of a data-driven line-of-business
application.  It is shared by both TempHire clients, which include it as a git submodule in their
`server` folder:

- [temphire.angular](https://github.com/Breeze/temphire.angular) - **Angular 22** with Optimus UI;
- [temphire.react](https://github.com/Breeze/temphire.react) - **React 19** with Mantine and Vite.

It is **ASP.NET Core 10** with the **Breeze .NET server 8**
([breeze-server-v3](https://github.com/Breeze/breeze-server-v3)) and **EF Core 10** on SQL Server.
It serves the Breeze metadata, queries and saves, signs users in as its own OAuth 2.1 authorization
server, confines every user to their company's data, and runs **Quinn**, an AI assistant, through
an MCP server of its own.  The clients' READMEs describe the application as a whole, how it came
from the original Silverlight and WPF versions, and the client side.

**Architecture diagrams.**  [TempHire's architecture](docs/ARCHITECTURE.md) is a C4 model of the
system: its context, its containers (the two clients, this server, the two databases) and the
server's components.  [Quinn's architecture](docs/QUINN-ARCHITECTURE.md) shows the assistant's
components, the flow of a question and of a change, and why it is built that way.

> **A note on the .NET version.** The server targets **`net10.0`** (LTS, supported to November
> 2028) with the 10.0.x package set. It stays on .NET 10 rather than .NET 11 because Breeze 8
> supports .NET 8, 9 and 10, and `Breeze.Persistence.EFCore` 8 requires EF Core 10 (it pins
> `Microsoft.EntityFrameworkCore.Relational` to `[10.0.0, 11.0.0)`).

**Contents**

- [Prerequisites](#prerequisites)
- [Running it](#running-it)
  - [Sample users](#sample-users)
  - [Swagger](#swagger)
  - [In a client repository](#in-a-client-repository)
  - [Tests](#tests)
- [Quinn, the assistant](#quinn-the-assistant)
  - [How it works](#how-it-works)
  - [Ollama or Claude](#ollama-or-claude)
  - [Setting up Ollama](#setting-up-ollama)
  - [Setting up Claude](#setting-up-claude)
  - [Prompt caching](#prompt-caching)
  - [Budgets: usage and quotas](#budgets-usage-and-quotas)
- [Multi-tenancy](#multi-tenancy)
  - [Query limits](#query-limits)
- [Users and sign-in](#users-and-sign-in)
  - [Using TempHire's MCP server from Claude Code](#using-temphires-mcp-server-from-claude-code)
  - [Roles](#roles)
  - [Adding an external provider such as Microsoft Entra ID](#adding-an-external-provider-such-as-microsoft-entra-id)
- [Validation](#validation)
  - [Validating the database as it will be after the save](#validating-the-database-as-it-will-be-after-the-save)
  - [Concurrency](#concurrency)
  - [Database constraints](#database-constraints)
- [Address completion](#address-completion)
- [The database schema](#the-database-schema)
- [Using a different database](#using-a-different-database)
  - [Full-Text Search (optional)](#full-text-search-optional)
- [Configuration](#configuration)
- [Layout](#layout)
- [Working on it with an AI assistant](#working-on-it-with-an-ai-assistant)
- [Known gaps](#known-gaps)
- [Credits](#credits)

---

## Prerequisites

- [.NET SDK](https://dotnet.microsoft.com/download) — the 10.0 SDK or later
- SQL Server **LocalDB** (ships with the Visual Studio "Data storage and processing" workload and
  with [SQL Server Express](https://www.microsoft.com/sql-server/sql-server-downloads)), or any
  SQL Server instance — see [Using a different database](#using-a-different-database).  An
  instance with Full-Text Search gives Quinn a better search of the people's summaries and past
  jobs; see [Full-Text Search (optional)](#full-text-search-optional)
- For Quinn, one of: [Ollama](https://ollama.com) with the `qwen3:4b-instruct` model, the default
  (see [Setting up Ollama](#setting-up-ollama)); or an Anthropic API key for Claude (see
  [Setting up Claude](#setting-up-claude)).  The rest of the app works without either; Quinn then
  explains that the model isn't available.  Ollama needs a GPU to be usable: an NVIDIA card with at
  least 4 GB of video memory for the default model (see [Setting up Ollama](#setting-up-ollama)).

## Running it

```
cd TempHire.Server
dotnet run
```

It listens on `http://localhost:5000`.  On startup it brings two databases (`TempHire` and
`TempHireIdentity`) up to date with EF Core migrations, creating them on the first run, and seeds
them: two companies, two users each, and 25 staffing resources per company.  Harbor Staffing's
include the nine people the original sample shipped with.  See
[The database schema](#the-database-schema) for why migrating on startup is fine here but not in
production.

`TempHire.slnx` holds the three projects, for Visual Studio or Rider.

### Sample users

The password is **`password`** for all of them:

| User | Company | Role |
|---|---|---|
| `anna@harbor.test` | Harbor Staffing | Editor |
| `ben@harbor.test` | Harbor Staffing | Reader |
| `emma@harbor.test` | Harbor Staffing | none |
| `carla@summit.test` | Summit Talent | Editor |
| `david@summit.test` | Summit Talent | Reader |
| `felix@summit.test` | Summit Talent | none |

An **Editor** can add, change and delete staffing resources; a **Reader** can only look at them;
a user with **no role** can sign in, and talk to Quinn about its name, but sees none of the
company's data (see [Roles](#roles)).  The server creates any sample user that is missing on every
start, so a database seeded before one was added gets it too.  When the server runs in the Development environment, its sign-in page lists
the sample users, and a click on one signs in as that user; anywhere else it doesn't offer them.

### Swagger

In the Development environment the server describes its API with
[Swashbuckle](https://github.com/domaindrivendev/Swashbuckle.AspNetCore): Swagger UI at
**`http://localhost:5000/swagger`**, and the OpenAPI document at `/swagger/v1/swagger.json`.  The
server's own root, `http://localhost:5000/`, goes straight there, unless a client build has been
copied into `wwwroot`, which then keeps its place at `/`.  In a client repository, use the port that
client's server runs on (5100 for React).

- **Signing in.**  Every endpoint needs an access token.  Click **Authorize**, then **Authorize** in
  the dialog (the client id and the `staffing` scope are filled in): the sign-in page opens in a
  popup, and after signing in Swagger UI sends the token with every request.  Swagger UI is an OAuth
  client of its own, `temphire-swagger`, registered at startup in Development only, with PKCE and no
  secret.  Its tokens are good at the API only, not at the MCP endpoint.
- **What it describes**: the `api/` endpoints, each with what it does, its parameters, its
  responses and who may call it.  Not the OAuth endpoints (`connect/*`, the sign-in pages, client
  registration) or the MCP endpoint.  The descriptions come from the controllers' `///` comments, so
  a new endpoint is documented where it is written; `SwaggerDocumentTests` fails for one without a
  summary or with an undescribed response.
- **Json.NET.**  The schemas come from Swashbuckle's Newtonsoft support, so they match what the API
  sends: PascalCase on the Breeze endpoints, camelCase on the others.  The `$id`, `$ref` and `$type`
  properties Breeze adds to every answer are not in the schemas.
- **Breeze queries** (`IQueryable` endpoints) take their query as the whole query string, JSON such
  as `?{"where":{"LastName":"Fuller"},"take":5}` URL-encoded.  OpenAPI can't describe a nameless
  query string, so from Swagger UI they return every row you may see.  A **save** takes a Breeze save
  bundle, which a Breeze client builds; Swagger UI shows its endpoint but can't help write one.
- **Not in production.**  `SwaggerSetup` is only added in Development, like the sample users on the
  sign-in page.

### In a client repository

Each client repository has this repository as a submodule in `server/`.  Clone the client with
`--recurse-submodules`, or run `git submodule update --init` in a clone that was made without it.
The client runs the server from there: its README shows how, and its `npm run build:server` writes
the production build into `server/TempHire.Server/wwwroot`, which the server then serves from its
own origin (see `Program.cs`).

**What differs per client** goes in `server.appsettings.json`, in the client repository's root next
to `server/`.  The server reads it after `appsettings.json` and the launch profile, so its settings
win; the command line still wins over it.  The Angular client uses the defaults and has none; the
React client's lets both versions run side by side, each with its own data:

```json
{
  "urls": "http://localhost:5100",
  "ConnectionStrings": {
    "TempHire": "Server=(localdb)\\MSSQLLocalDB;Database=TempHireReact;...",
    "TempHireIdentity": "Server=(localdb)\\MSSQLLocalDB;Database=TempHireReactIdentity;..."
  },
  "AllowedClientOrigins": [ "http://localhost:5173" ]
}
```

To work on the server from a client repository, change and commit in `server/` as in any clone of
this repository, push it, and then commit the submodule's new commit in the client repository.

### Running in Production

The Development environment gives the server what it needs without any setup: OpenIddict's
development certificates, plain HTTP for OAuth, the sample users on the sign-in page and Swagger UI.
To try it as it would run anywhere else:

1. **Make the two certificates** OpenIddict signs and encrypts its tokens with, as PFX files outside
   the repository (see `OAuth:SigningCertificate` in [Configuration](#configuration)).  Self-signed
   is fine; in PowerShell:

   ```powershell
   $dir = "$env:USERPROFILE\.temphire"; New-Item -ItemType Directory -Force $dir | Out-Null
   $password = "choose one"
   foreach ($c in @{ Name = 'signing'; Usage = 'DigitalSignature' }, @{ Name = 'encryption'; Usage = 'KeyEncipherment' }) {
     $rsa = [Security.Cryptography.RSA]::Create(2048)
     $request = [Security.Cryptography.X509Certificates.CertificateRequest]::new(
       "CN=TempHire $($c.Name)", $rsa, 'SHA256', [Security.Cryptography.RSASignaturePadding]::Pkcs1)
     $request.CertificateExtensions.Add([Security.Cryptography.X509Certificates.X509KeyUsageExtension]::new($c.Usage, $true))
     $cert = $request.CreateSelfSigned([DateTimeOffset]::Now.AddMinutes(-5), [DateTimeOffset]::Now.AddYears(2))
     [IO.File]::WriteAllBytes("$dir\$($c.Name).pfx", $cert.Export('Pfx', $password))
   }
   ```

2. **Point the server at them** with environment variables, in the shell that runs it: user secrets
   are only read in Development.

   ```powershell
   $env:OAuth__SigningCertificate__Path = "$dir\signing.pfx"
   $env:OAuth__SigningCertificate__Password = $password
   $env:OAuth__EncryptionCertificate__Path = "$dir\encryption.pfx"
   $env:OAuth__EncryptionCertificate__Password = $password
   ```

3. **Run it in Production**, and open it over HTTPS: outside Development OpenIddict accepts only
   HTTPS requests.  The `--` hands `--environment` to the server; `dotnet run` has an option of
   that name that only sets an environment variable.

   ```powershell
   dotnet run -- --environment Production
   ```

   Then open `https://localhost:5001`.  The React client's `server.appsettings.json` listens on
   HTTP only, so add an HTTPS URL there: `dotnet run -- --environment Production --urls
   "https://localhost:5101;http://localhost:5100"`, then `https://localhost:5101`.

The app itself comes from `wwwroot`: build it there first with the client's `npm run build:server`.
Without the certificates the server stops at startup and says which setting is missing.

### Tests

```
dotnet test
```

`TempHire.Server.Tests` has about 390 tests, most against an in-memory SQLite database, so they run
real SQL and need no SQL Server.  `StaffingResourceFullTextSearchTests` need Full-Text Search, so they run on SQL
Server: the local default instance, or the one in the `TEMPHIRE_TEST_SQLSERVER` environment
variable (a connection string without a database).  Each test class creates a database of its own
with the migrations and the full-text indexes, and drops it afterwards; without such a server,
those tests are skipped and say why.  The keyword search, the default, is tested on SQLite
(`StaffingResourceKeywordSearchTests`, and the tool itself with a stand-in search in
`StaffingResourceFreeTextSearchToolTests`).

| Tests | What they cover |
|---|---|
| `SaveRulesTests` | Saves through the real save pipeline: lookups are read-only, another company's rows can't be changed, the validation rules hold against the database as it will be after the save (deleting the last address alone, two users together), errors name the property as the client knows it, and phone numbers are saved as `(206) 555-1234` whichever way they came |
| `PhoneNumberFormatterTests` | The C# twin of the clients' `formatPhoneNumber`, with the same cases: every accepted format becomes `(206) 555-1234`, anything without ten digits is left alone |
| `ConcurrencyTests` | Optimistic concurrency: which entities carry a version, how a save increments it, and that changing or deleting a row someone else changed is a conflict that writes nothing |
| `DuplicateKeyTests` | Adding a record that is already stored, as when the same save is sent twice, is a conflict on that record that writes nothing, on SQLite and on SQL Server |
| `ApiExceptionFilterTests` | The error responses: their status, messages written for the client sent as they are, and any other error's text logged and, outside development, not sent |
| `SaveAggregatesTests` | Finding, locking and loading the aggregates a save concerns works for any aggregate, shown with a model of its own, and every child in TempHire's model names its root |
| `ResourceLockTests` | Saves of one staffing resource take turns: a save locks the resources it concerns before it validates, in a fixed order |
| `DatabaseConstraintTests` | The database's constraints: a save they refuse gets the rule's message, values that break a rule within a row are refused, and rows can trade values in one save |
| `SampleDataTests` | All the sample data passes every rule the server checks on a save, with a positive control |
| `SampleUserTests` | The sample users: each company has an editor, a reader and a user without a role, and a missing one is added on the next start, without changing the others |
| `DateOnlyTests` | Date of birth, hire date and a job's dates are calendar dates: `DateOnly` in the Breeze metadata, `"2005-08-04"` on the wire both ways, stored as that day |
| `ResourceQueryTests` | The staffing resource queries return what the client asks for, and load related collections with one SQL query each (the client's load and Quinn's) |
| `AuthorizationRulesTests` | Every controller action declares who may call it, and the save and Quinn's tools check the same roles as the policies |
| `AddressSuggestionTests` | Address completion, with a stand-in for Photon under the app's own setup: what is taken from Photon's answer, the gaps filled from the typed text, the cache (the same text asks Photon once, also when asked at the same moment; a failure isn't cached), the timeout and the circuit breaker, and the endpoint's states and labels |
| `AddressUpdateToolsTests` | Changing an address through the MCP tools, with an MCP client over HTTP and a stand-in for the user: which address, completing the new one (with the house number and ZIP code Photon lacks), and the save only after the user confirms, through the save interceptor; another resource's or company's address, a change that breaks the rules, a reader, and an answer the tool never asked for change nothing |
| `PhoneNumberUpdateToolsTests` | Changing a phone number through the MCP tools, the same way: checking and formatting the new number with the phone number rules, which phone number (never asked for an invalid number), and the save only after the user confirms; an invalid number (not formatted into a valid one), another resource's or company's phone number, and a reader change nothing |
| `ToolResultChangesTests` | What the tools of an answer saved, read from their results for the client to refresh and to keep with the answer, and only what a result reports under `changed` |
| `StaffingResourceFreeTextSearchToolTests` | Quinn's `staffing_resource_free_text_search` with a stand-in search: the text passed on trimmed and cut to 200 characters (none without a word in it), a person's score as their summary's plus their best job's, ties by name, the summary and only the jobs that matched, the limit, another company's people left out even if a search returned them, and that the result says how the search it was given searched |
| `StaffingResourceFullTextSearchTests` | The search Program.cs registers with Full-Text Search on, on SQL Server: a word in a summary or only in a job description (and whose job), a whole question, other forms of a word, a better match scoring higher, and nothing from another company |
| `StaffingResourceKeywordSearchTests` | The search Program.cs registers with Full-Text Search off, the default: the same questions, a point per word found, common words and `LIKE` wildcards finding nothing, and that it says matches may be missing |
| `SearchWordsTests` | How a keyword search cuts a text into words: no common or one-letter words, simple endings cut off, at most eight |
| `QuinnQuestionsTests` | The questions Quinn's answer waits on: only the user asked can answer, once, with one of the choices offered; a question whose answer stream ends is cancelled |
| `QuinnAgentTests` | Quinn's answer stream over HTTP, with a scripted model and the real tool loop, MCP client and MCP server: a change confirmed after the first token expired is saved with the answer's token, each change is reported before the next question, Quinn is told the user's date, text after a tool call starts a new paragraph, a timeout is reported as an error, and an MCP endpoint that can't be reached isn't blamed on Ollama; and, with the real Claude client on scripted responses, what a stopped, failed or finished answer is charged |
| `UserTimeZoneTests` | The user's date today, from the time zone the client sends: either side of midnight, daylight saving time, and the UTC date for a name that is missing, unknown or not an IANA name |
| `QuinnUsageTests` | Quinn's budgets: days, weeks and months in UTC, which rule applies, what tokens cost (cache reads and writes included), and which budget stops a user and until when |
| `BreezeQueryLimitsTests` | The query limits over HTTP, through the real filter pipeline: the 1000-row cap, how deep each endpoint may expand or select, that no `[BreezeQueryFilter]` attribute leaves a limit out, and rows in key order unless the client's `orderBy` replaces it |
| `SwaggerDocumentTests` | The Swagger description, generated as the server generates it: only the API, every endpoint with a summary and described responses, 401 and the role policies' 403, and Json.NET's property names |

---

## Quinn, the assistant

Quinn answers questions about the signed-in user's company's staffing data, in plain language:
*Who knows SQL?*, *How many people do we have in each state?*, *Who has worked as a project
manager?*, *Who speaks French?*  The clients show Quinn in a chat pane, and link the people Quinn mentions to their
records.

Ask Quinn about their name, and they tell you where it comes from: *Punch*, the drink, is named
after the Hindi *panch*, five, for its five ingredients, and TempHire began on IdeaBlade's Punch
framework.  *Quinn* comes from the Latin *quinque*, five as well.

Quinn sticks to that: ask for a Hello World program, a poem or the capital of France, and they
say kindly that they can only help with the company's staffing data.  The rule is in the system
prompt (`QuinnPersona.Scope`), not in a filter on the words of the question or answer, which
would only guess; a small local model keeps to it less reliably than Claude.

### How it works

Everything runs in this server, behind the same sign-in as the rest of the app.  (The same, as
C4 component and sequence diagrams: [Quinn's architecture](docs/QUINN-ARCHITECTURE.md).)

```
client ──POST /api/agent/chat──► AgentController ──► QuinnAgent ──► IChatClient (Ollama or Claude)
 (pane)  (access token)                                 │                  │ tool calls
                                                        └── MCP client ────┴──► /mcp (MCP server)
                                                          (user's token)          StaffingResourceTools ──► EF Core
                                                                                  editors only:
                                                                                  StaffingResourceChoiceTools,
                                                                                  AddressUpdateTools,
                                                                                  PhoneNumberUpdateTools
```

- **The client** only shows the conversation.  It sends the conversation so far to
  `POST /api/agent/chat` and appends the answer; the server keeps no chat state.
- **Answers stream.**  `api/agent/chat` answers with newline-delimited JSON: the text in pieces as
  the model writes it, the people the answer can mention as the tools return them (see below), and
  `done` at the end.  While tools run, nothing streams.  This matters most with a local model,
  which writes slowly; Claude often thinks before answering on tool results and then delivers most
  of the answer at once.
- **The agent** (`TempHire.Server/Agent/`) uses
  [Microsoft.Extensions.AI](https://learn.microsoft.com/dotnet/ai/microsoft-extensions-ai):
  `ChatClientFactory` builds an `IChatClient` for the configured provider, with automatic function
  invocation, and `QuinnAgent` gives it Quinn's system prompt (`QuinnPersona`) and the MCP server's
  tools.  `AgentController` (`api/agent/info`, `api/agent/chat`) is the HTTP entry point.
- **The MCP server** (`TempHire.Server/Mcp/`) uses the
  [MCP C# SDK](https://github.com/modelcontextprotocol/csharp-sdk) and is mapped at `/mcp` with
  `RequireAuthorization()`.  MCP has no groups of tools, so each tool's name starts with the entity
  it works on (`staffing_resource_...`); another workspace's entity would get tools of its own, with
  its own prefix.  The tools in `StaffingResourceTools` are read-only: search people by name,
  skill or location, one person's details, skills, rate statistics, counts by location, work
  history, and words in the free text (summaries and job descriptions: languages, degrees,
  certifications).  That last one, `staffing_resource_free_text_search`, takes the model's text ("speaks French")
  and hands it to the `IStaffingResourceFreeTextSearch` it is given.  `Program.cs` registers one of
  two (`TempHire.Server/FreeTextSearch/`) from the configuration, so the tool doesn't know which, and
  its tests give it a stand-in; see [Full-Text Search (optional)](#full-text-search-optional).  By
  default, a ranked keyword search (`StaffingResourceKeywordSearch`): the text's words, without common ones and simple endings, each looked for with
  `LIKE` in `StaffingResources.Summary` and `WorkExperienceItems.Description`, scoring a point per
  word found.  With Full-Text Search on, the text goes whole to `FREETEXTTABLE` over full-text
  indexes on those columns (`StaffingResourceFullTextSearch`), which matches the forms of each word ("speak" also
  finds "speaks") and ranks the matches; SQL Server adds a change to the indexes in the background,
  so a summary saved a moment ago may not be found yet.  Either way the best matches come first,
  and the result says which search ran (`searchStrategy`, and a note for the model).  Quinn tells
  the user the first time in a conversation; after a keyword search, that the database has no
  full-text search, so the answer may miss people, and that a SQL Server with Full-Text Search
  gives better answers.  The tools query with **EF Core LINQ, not SQL**, through the same
  `TempHireDbContext` as Breeze, so the tenant filter applies to them as to everything else.  The
  one piece of SQL, `FREETEXTTABLE`, only returns keys and ranks; the tool joins them in LINQ to
  the entity sets, which the filter limits.  The tools in
  `AddressUpdateTools` and `PhoneNumberUpdateTools`, after `StaffingResourceChoiceTools` has settled
  whose, let an editor change an existing address or phone number, and nothing else; see
  [Changing an address through Quinn](#changing-an-address-through-quinn) and
  [Changing a phone number through Quinn](#changing-a-phone-number-through-quinn).
- **The agent calls the MCP server as the user.**  `QuinnAgent` connects to `/mcp` over HTTP with
  the signed-in user's own access token, so the tools run with that user's identity and company.
  Nothing in the agent can reach another company's data, whatever the model asks for.  The app's
  tokens are issued for both the API and the MCP endpoint for this reason.  Other MCP clients,
  such as Claude Code, sign in to `/mcp` themselves; see
  [Using TempHire's MCP server from Claude Code](#using-temphires-mcp-server-from-claude-code).
  The server calls `/mcp` at the address the client's request came in on, so it must be able to
  reach itself there, also in a container or behind a proxy.  If it can't connect or list the tools,
  Quinn replies that it can't connect to TempHire's data, whichever model it uses, and the log has
  the address and the cause.
- **Links to people are made by the client, from people the server names.**  The model doesn't
  write links, and neither does the server: what a link to a person looks like depends on the
  client, and another client, a mobile app say, would link differently.  The tools return each
  person's id along with their name.  `ToolResultPeople` picks those people out of the tool results
  of the answer, and the stream sends them to the client as a list of names and ids.  The tools
  return full names, middle name included, and a full name beats someone else's short form, so
  "Jane Doe" and "Jane M Doe" each keep their own id; a name that still fits two people is left
  out.  The client turns those names in the answer into links to the person's record, so only
  people the tools really returned are linked, and always to the right record; a name the model
  gets wrong, or invents, stays plain text.

### Changing an address through Quinn

An experiment in letting Quinn change data, safely: an **editor** can ask Quinn to change an
existing address of a staffing resource (*Change Ann Lee's home address to 908 W Capital Way,
Tacoma*).  Nothing else can change: no new address, no other property, no other data, except
an existing phone number, which works the same way (see
[Changing a phone number through Quinn](#changing-a-phone-number-through-quinn)).  These changes
work well with Claude, but not with the default small Ollama model: see
[Ollama or Claude](#ollama-or-claude).

**The person comes first.**  Whatever else the user said, Quinn starts with
`staffing_resource_choose` and the name the user gave (`StaffingResourceChoiceTools`, shared with
the phone number change).  Nobody of that name: Quinn says so and asks who they meant, without
asking for the new address.  Several people (*Nancy*, and there are two): the pane shows them as
radio buttons, with the city of each one's primary address to tell two of one name apart.  One
person who matches only part of the name: the pane asks *Do you mean Nancy Davolio (Seattle, WA)?*,
with Confirm and Cancel.  A full name that fits one person asks nothing.

Then Quinn asks for the new address if the user hasn't given it, naming the person in full.  With
the address, the system prompt has it make all the remaining tool calls in one answer, starting
again with `staffing_resource_choose`: the conversation comes back without earlier answers' tool
calls, so the ids they returned are gone by the next message.  The prompt asks for the full name
there, but the model doesn't always pass it (it passed *Li* again, and the user had to pick the
same person twice), so the server remembers whom the user picked or confirmed for a name
(`ChosenPeople`): per user, for 15 minutes, until a change is saved or the user cancels.  The
same name again finds that person without a question.  The prompt also tells Quinn to leave
the choices and the confirmation to the tools, rather than ask in its own text.  A tool given an
unknown person id says to choose the person again by name and go on, rather than only that nobody
was found (the phone number tools do the same).

1. **The new address, completed.**  `complete_address` asks [Photon](#address-completion) for it.
   Photon's U.S. house numbers have gaps, so a match that is only the street gets the house number
   the user typed, and a match without a ZIP code the user's ZIP code if it is in the match's state,
   as in the address form (see
   [Address completion](#address-completion)).  If Photon fails (down, too slow, an error), Quinn
   says the address service couldn't be reached, with the reason, and to contact the
   administrator; it doesn't ask the user to check the address.  Several matches: the pane
   shows them as radio buttons, with OK and Cancel; after Cancel, Quinn asks for a corrected address
   and tries again.  This comes before the choice of address, as checking the new number does for
   phone numbers: an address that can't be completed, or a Photon that is down, ends the change
   before the user has picked anything.
2. **Which address.**  `staffing_resource_choose_address` takes the person and the address type, if the
   user named one.  If they named none and the person has several addresses, or named one the
   person doesn't have, the chat pane shows the addresses as radio buttons, with OK and Cancel.
3. **Check, confirm, save.**  `staffing_resource_update_address` checks the change, then the pane
   shows whose address changes, the current address and the new one, with Confirm and Cancel.  Only
   Confirm saves it.

**The user answers, not the model.**  The choices and the confirmation are
[MCP elicitations](https://modelcontextprotocol.io/specification/2025-11-25/client/elicitation):
the tool asks the user, through the MCP client, in the middle of its call.  The model only sees the
tool's result, so it can't pick or confirm for the user, and neither can text in the data that it
reads.  The MCP server is stateless, so a question travels as a multi round-trip request
(SEP-2322, in the `2026-07-28` protocol revision): the tool answers its first call with the question and a
request state, and the client calls again with the user's answer.  The request state is the
question's fingerprint, protected with ASP.NET Core Data Protection for that user for 15 minutes
(`Mcp/UserInput.cs`), so an answer counts only for the question it was given to: a client can't
answer a question it was never asked, and an answer to an address that has changed since is asked
again.  An MCP client without multi round-trip requests gets a refusal.

**How the question reaches the user.**  `QuinnAgent` is the MCP client.  Its elicitation handler
puts the question in the answer stream (an `input` line with the question and its choices), and
waits for the user's click, which the client posts to `api/agent/answer`; `QuinnQuestions` holds
the waiting question until then, for that user only, for up to 10 minutes.  Unanswered, it counts
as cancelled.  The agent goes on with the access token the answer was posted with: the client
renews its token before it expires, while the one the question started with may have expired by
then.  Claude Code and other MCP clients that support elicitation ask the user in their own way.

**What the update checks, whatever the model passes** (`AddressUpdateTools`):

- **An editor.**  `McpAccessRules` leaves these tools (and `staffing_resource_choose`) out of the tool list for anyone else, so
  the model isn't offered them, and refuses their calls; the tools check the role again.
- **The right company.**  The staffing resource and the address belong to the user's tenant: the
  query filter already sees to that, and the tools check the rows' tenant as well.
- **The right person.**  The address's `StaffingResourceId` is the staffing resource's id.
- **Only an existing address, and only its street, city, state and ZIP code.**
- **The validation rules, explicitly, before the user confirms**: the same check the save
  interceptor makes (`TempHirePersistenceManager.ValidateAsync`), so the user is never asked to
  confirm a change that can't be saved.

**Saved through the save interceptor.**  The change is saved as a Breeze save bundle that the tool
builds, through `TempHirePersistenceManager`, so everything a client save goes through applies:
the editor check, the entity-type check, the audit columns, the row version, the validation again,
and the tenant check on the write.  An address someone else changed since it was read is a
conflict, and nothing is saved.

**After the change.**  The tool's result lists what it saved (`changed`), and `QuinnAgent` passes
that on in the answer stream as a `saved` line (`ToolResultChanges`) as soon as the tool returns,
before any further question, taken from the tool result, never from the model.  The clients
announce it as a save: the search list reloads, and Resource Management reloads the
resource it shows.  A user who is editing that resource with unsaved changes
is asked whether to discard them; if not, the rest of the record is refreshed and their changes
stay, ready to save.  Each change also has a one-line summary, which the client keeps with the
answer and sends back with the conversation; `AgentController` puts it in front of that answer
(`[Saved in this answer: ...]`).  The conversation comes back without the tool calls of earlier
answers, and without the summary Quinn, seeing an answer that said it had changed an address and
no update behind it, took the change back on the next question.

### Changing a phone number through Quinn

An **editor** can also ask Quinn to change an existing phone number of a staffing resource
(*Change Ann Lee's mobile number to 253.555.0147*), in three steps like the address's, with the
same checks (`PhoneNumberUpdateTools`; what the two share is in `Mcp/EditingTools.cs`).  The
person comes first here too, with `staffing_resource_choose`, before Quinn asks for the new
number.  After that the order is the address's as well: the new number is checked before the choice
of phone number.  One the rules refuse is no change at all, so the user isn't asked which phone
number to change until the new one is valid.

1. **The new number, checked and formatted.**  `format_phone_number` checks the number against the
   phone number's rules in the validation metadata (`PHONE_NUMBER_FORMAT`, the rules the clients
   check as the user types) and returns it written the preferred way, `(206) 555-1234`
   (`PhoneNumberFormatter`, the C# twin of the clients' `formatPhoneNumber`), or the rule's message,
   for Quinn to ask for a corrected number.  A number the rules refuse is never formatted into one
   they accept: `253-555.0147` mixes its separators and stays refused, although it has ten digits.
2. **Which phone number.**  `staffing_resource_choose_phone_number` takes the person, the new number and the
   phone number type, if the user named one (*mobile*, *work phone*).  It checks the new number
   again first, and refuses an invalid one without asking, so a model that skips step 1 can't have
   the user pick for a number that will be refused.  If the user named no type and the person has
   several phone numbers, or named one the person doesn't have, the pane shows them as radio buttons.
3. **Check, confirm, save.**  `staffing_resource_update_phone_number` checks the change - an
   editor, the user's company, the person's phone number, only its number, the validation rules on
   the number as given - then formats it, so the pane shows the number as it will be saved, with
   Confirm and Cancel.  A number that is the stored one written another way is no change.  It is
   saved through the save interceptor, as a Breeze save bundle, like the address; the result's
   `changed` entry has the client reload the person, as after an address change.

The save interceptor formats every phone number it saves anyway (see [Validation](#validation)),
so the tool's own formatting is for the confirmation: the user confirms what is stored.

### Ollama or Claude

The `Agent` section of `TempHire.Server/appsettings.json` picks the model:

```json
"Agent": {
  "Provider": "Ollama",            // or "Claude"
  "MaxToolCalls": 8,
  "Ollama": { "Endpoint": "http://127.0.0.1:11434", "Model": "qwen3:4b-instruct", "ContextLength": 8192 },
  "Claude": { "Model": "claude-sonnet-5-5", "MaxTokens": 4096 }
}
```

**Ollama** is the default: free, local, and nothing leaves your machine.  A 4-billion-parameter
model is a good demo but not a careful analyst; it sometimes misreads a tool's result, which is why
the clients note that Quinn can make mistakes.  **Claude** gives noticeably better answers.

**Small local model or large hosted one: the same Quinn, different results.**  Both get the same
system prompt, the same tools and the same data; only the model differs, and that shows mostly in
how well it uses the tools.  Asked "Who has the Test skill?" (two people have it):

- **qwen3:4b-instruct on a laptop GPU with 4 GB** found them in about three of four tries.  The
  rest of the time it answered "I don't have information about a 'Test' skill" without looking, or
  called `staffing_resource_list_skills`, which only counts people per skill, and stopped there.  Even when it got
  it right it tended to write "let me look that up" before calling a tool, and it often took two
  rounds of tools where one would do.  The system prompt's rules - call a tool first, use
  `staffing_resource_search` to find people - took it from none of three tries to most, and that
  is about as far as wording gets a model this size.  Forcing a tool call isn't possible either:
  Ollama's API has no setting for it.
- **Claude**, asked the same question, called the search tool straight away and named both people,
  with nothing like "let me look that up" in the answer.

**Changing data needs a bigger model than `qwen3:4b-instruct`.**  An address or phone number
change takes several tool calls in the right order, and the 4B model is not good at it: it loses
track of the steps, and it has told the user a change was saved when it never was.  Rewording the
system prompt and the tools' messages helped only partly.  Claude handles them much better.  The
data stays safe either way, since nothing is saved until the user clicks Confirm in the pane and
the client reloads the record only on a save the tool reports (see
[Changing an address through Quinn](#changing-an-address-through-quinn)), but with the small model
believe the pane and the refreshed record, not Quinn's words.  Use it to try out questions; use
Claude, or a larger local model, to try out changes.

**A larger local model gives better results, if the hardware can hold it.**  Ollama has larger
models with tool calling, such as `qwen3:8b`, `qwen3:14b` and `qwen3:32b`; each needs more GPU
memory than the last (`qwen3:8b` about 5 GB), and a model that doesn't fit runs partly on the
processor, which is far slower.  The model is a setting: pull it and set `Agent:Ollama:Model` in
`appsettings.json` (see [Another model](#setting-up-ollama) below).

**The context window** (`Agent:Ollama:ContextLength`, in tokens) is everything the model sees and
writes in one call.  Ollama's own default depends on the GPU's memory, 4096 on a 4 GB card, and
what doesn't fit is dropped without an error.  Quinn's system prompt and tools alone take about
3,600 tokens for an editor, so with 4096 the first search result filled the window, and Ollama
dropped the start of the conversation - the system prompt and the tools with it.  Quinn then
stopped finding people and its answers went wrong.  The server asks for 8192.  A larger window
takes GPU memory from the model: on the 4 GB laptop GPU above, 30 of its 37 layers fit with 8192,
and the rest run on the slower processor.

### Setting up Ollama

**Hardware.**  Ollama runs the model on an NVIDIA GPU (it also supports some AMD cards, and Apple
Silicon on a Mac).  Without one it runs on the processor, which works but is slow.  The default
model, `qwen3:4b-instruct`, needs about 4 GB of video memory; a larger model needs more, and the
part that doesn't fit runs on the processor.  Even on a GPU, Ollama answers nowhere near as fast as
Claude, though the more powerful the GPU, the faster it is.

1. **Install Ollama** from <https://ollama.com/download>: the installer on Windows and macOS, or
   `curl -fsSL https://ollama.com/install.sh | sh` on Linux.  It runs in the background and serves
   its API at `http://127.0.0.1:11434`, the endpoint in `appsettings.json`.
2. **Download the model** (about 2.5 GB):

   ```
   ollama pull qwen3:4b-instruct
   ```

3. **Check it** - the model is listed, and answers:

   ```
   ollama list
   ollama run qwen3:4b-instruct "Say hello"
   ```

4. **Start the server** (or restart it) and open Quinn's pane.  Its header shows
   *qwen3:4b-instruct via Ollama*.  If Ollama isn't running, Quinn replies that it can't reach
   Ollama, with the endpoint and the `ollama pull` command to check.

The first question after Ollama starts takes longer while the model loads into memory; Ollama
unloads it again after a few idle minutes.

**Another model.**  Quinn needs a model that supports tool calling: in the
[Ollama library](https://ollama.com/library) those are tagged *tools*.  Pull it and set
`Agent:Ollama:Model` to its name.  A larger model answers more reliably, if your machine has the
memory for it.  To use Ollama on another machine, set `Agent:Ollama:Endpoint` to its address.

### Setting up Claude

Claude needs an Anthropic API key (from the [Claude Console](https://platform.claude.com)), which
belongs in the server's [user secrets](https://learn.microsoft.com/aspnet/core/security/app-secrets),
never in `appsettings.json`.  `Set-ClaudeApiKey.ps1` prompts for it and stores it there without
echoing it.  Run it from **PowerShell**, in this repository's root (the `server` folder of a client
repository):

```powershell
.\Set-ClaudeApiKey.ps1 -UseClaude   # prompts for the key, stores it, and switches Quinn to Claude
.\Set-ClaudeApiKey.ps1 -UseOllama   # back to Ollama; the key stays stored
.\Set-ClaudeApiKey.ps1 -Remove      # deletes the key
```

From Command Prompt, `.\Set-ClaudeApiKey.ps1` opens the script in Notepad instead of running it;
run it through PowerShell there:

```
powershell -ExecutionPolicy Bypass -File .\Set-ClaudeApiKey.ps1 -UseClaude
```

(`-ExecutionPolicy Bypass` also helps in PowerShell if it reports that running scripts is disabled.)

`-UseClaude` and `-UseOllama` set `Agent:Provider` in user secrets, which overrides
`appsettings.json` on your machine only.  Restart the server after either; Quinn's header then
shows the model in use.  User secrets are read in the Development environment; in production, set
`Agent__Claude__ApiKey` from your secret store.  Every copy of the server on a machine shares the
same user secrets, so a key stored once is used by both clients' servers.

### Prompt caching

With Claude, Quinn uses **prompt caching**: the parts of a request that the previous request also
sent are read from Anthropic's cache instead of being processed again, at a twentieth of the input
price on Claude Sonnet 5.5 ($0.10 instead of $2.00 per million tokens).  Writing to the cache costs
a quarter more than plain input ($2.50), so caching pays off from the first reuse.

Most of Quinn's input is repeated: every model call sends the tool definitions, the system prompt
and the conversation again, and a question takes at least two calls (one to call a tool, one to
answer with its results).  Two cache breakpoints cover it:

- **The system prompt** (`QuinnAgent`): the tools and the system prompt come first in every
  request and stay the same for a user all day, so every question reads them from the cache.
- **The end of each request** (Claude's automatic caching, set in `ChatClientFactory.OptionsFor`):
  each round of the tool loop reads everything before it, and pays full price only for what's new.

Entries last five minutes and every read renews them, so a user who keeps asking keeps the cache
warm.  Measured in the app, two questions in one conversation:

| | Input tokens | Read from cache | Written to cache | Cost | At full input price |
|---|---|---|---|---|---|
| "Who knows SQL?", nothing cached yet | 5,163 | 2,353 | 2,804 | $0.0103 | $0.0134 |
| The same question again within five minutes | 5,163 | 5,157 | 0 | $0.0035 | $0.0133 |
| A follow-up, "Which of them has the highest rate?" | 5,766 | 4,965 | 795 | $0.0049 | $0.0139 |

A follow-up reads the tools and the system prompt from the cache, but not the earlier question's
tool round: the client sends back only the text of the conversation.  Ollama runs locally and has
no such cache; the cache settings don't reach it.

To see the cache at work, set the `TempHire.Server.Agent.QuinnAgent` log level to `Debug`: every
model call then logs its input tokens, how many were read from and written to the cache, and its
output.  The question's summary (`Quinn used ...`) is logged at `Information`.

### Budgets: usage and quotas

Every answer from a paid model costs money, so Quinn has **budgets in US dollars**: per user and
per company (tenant), per day, week and month, for each model.  While one is used up, Quinn takes no
new questions from that user (or anyone in that company) until it starts over.  The clients show
where everyone stands on a usage page, and Quinn's pane says which budget is used up and how long
until it starts over.

**The budgets as shipped** (`Agent:Quotas` in `appsettings.json`), for Claude Sonnet 5.5:

| | Daily | Weekly | Monthly |
|---|---|---|---|
| Each user | $0.50 | $1.25 | $3.00 |
| Each company | $1.50 | $4.00 | **$10.00** |

A typical question is about 5,400 tokens over two model calls (one to call a tool, one to answer
with its results), 95% of them input - the system prompt, the tool definitions and the tool
results, sent again with each call.  At the full input price that would be about **$0.013**; with
[prompt caching](#prompt-caching) it's **$0.004-0.010**, depending on how much is already in the
cache.  Even at the uncached price a user can ask about **38 questions a day**, 95 a week and 230 a
month, and a company about **115 a day**, 300 a week and **770 a month**; with caching, two to three
times as many.  Longer conversations cost more per question, since the whole conversation is sent
each time.  The company's monthly limit is the budget; the others keep one day, or one user, from
using all of it.

Ollama costs nothing, so it has no limits; its usage is still counted and shown, in tokens.

**How usage is counted.**

- The model reports the tokens of every call it answers (Microsoft.Extensions.AI's
  `UsageContent`, which both providers send on a streamed answer, once per model call).
  `QuinnAgent` adds them up for the question, and `AgentController` records them when the answer
  ends, however it ends: finished, failed or cancelled.
- **A Claude call that is stopped or fails is charged an estimate**, so closing the pane just before
  the end of an answer doesn't get around the budgets.  The Anthropic client reports a call's usage
  only after the end of its response, so `TokenTally` also follows Claude's own events.  The first
  one has the input and cache tokens.  The output is Claude's own count if it has arrived, otherwise
  one token per three characters received (text, tool input and thinking), which errs on the high
  side.  A finished call's usage report replaces all of this, so nothing is counted twice.  It is
  not Anthropic's bill: output that was never received isn't counted, nor is a call stopped before
  its first event.  An interrupted Ollama call isn't counted; it is free, so only its token count
  is low.
- The question's **cost** is worked out from the model's prices in its quota rule, and stored with
  the tokens, in micro-dollars (millionths of a dollar), at the prices of that moment: a later price
  change doesn't rewrite the past.  Input read from or written to the prompt cache is counted
  separately (`CacheReadTokens`, `CacheWriteTokens`) and charged at its own price.
- The counts are rows in `QuinnUsage`, one per company, user, model and UTC day, in the business
  database.  The table has a context of its own (`QuinnUsageDbContext`, `Agent/Usage/`), apart from
  the business model that Breeze publishes, with its own migrations and migrations history table.
  Each question adds to its row in a single `UPDATE ... SET x = x + n`, so parallel questions can't
  lose counts.  A week or a month is the sum of at most 31 rows.
- Days, weeks (from Monday) and months are in **UTC**, so a budget starts over at midnight UTC: in
  the late afternoon or evening in the Americas.

**Before a question**, `AgentController.Chat` reads where the user and their company stand with the
model that would answer.  If a budget is used up it answers **429** with `Retry-After`, and a
message that names it and the wait: *"You've used up your daily Quinn allowance ($0.50).  You can
ask again in 6 hours and 41 minutes, when it starts over at midnight UTC."*
`GET api/usage` reports the same figures to the clients: per model, today, this week and this
month, for the user and for the company, in dollars and tokens, with the limits.

**A slight overrun is expected, and fine.**  A question is checked *before* it starts and then
answered in full, so the question that crosses a limit finishes - a user at $0.49 of $0.50 gets
their answer, and ends the day at about $0.50.  Questions that are already under way when a limit
is reached finish too.  In practice a budget can be overrun by about one question per user who was
asking at the time: a cent or two.  Stopping in the middle of an answer would save that cent and
lose the answer it paid for.

**Configuring the budgets.**  `Agent:Quotas` is a list of rules; the first that matches the model
Quinn uses applies:

```json
"Quotas": [
  {
    "Provider": "Claude",
    "Model": "claude-sonnet-5-5",
    "Prices": { "InputPerMillion": 2.00, "OutputPerMillion": 10.00,
                "CacheReadPerMillion": 0.10, "CacheWritePerMillion": 2.50 },
    "User": { "Daily": 0.50, "Weekly": 1.25, "Monthly": 3.00 },
    "Tenant": { "Daily": 1.50, "Weekly": 4.00, "Monthly": 10.00 },
    "Tenants": { "summit.test": { "Monthly": 25.00 } }
  },
  { "Provider": "Claude", "Prices": { "InputPerMillion": 10.00, "OutputPerMillion": 50.00, ... }, ... },
  { "Provider": "Ollama" }
]
```

- **`Provider` and `Model`** pick the models a rule applies to; without `Model`, every model of the
  provider.  Put a rule for one model before its provider's rule.  (A list rather than names as
  keys, because Ollama model names contain colons, which .NET configuration can't use in a key.)
- **`Prices`** are dollars per million tokens, as the provider lists them.  `CacheReadPerMillion`
  and `CacheWritePerMillion` are the prompt cache's prices; the write price is the one for
  5-minute cache writes, which is what Quinn uses.  Left out, they err on the safe side: reads are
  charged at the input price, writes at 1.25 times it.
- **`User`** and **`Tenant`** are the dollar limits per day, week and month.  A limit left out or
  `null` is **unlimited**, and a rule without limits makes the model unlimited.
- **`Tenants`** gives a company a budget of its own, by its email domain - a company on a bigger
  plan, say.  Only the limits it names replace the rule's `Tenant` limits.
- **The second Claude rule is a safety net.**  A Claude model without a rule of its own is charged
  at the highest Claude price under the same budget, so switching Quinn to another model can never
  make it free or overspend the budget; it only gets fewer questions until it has its own rule with
  its real prices.  A model that no rule matches at all is free and unlimited, so give every paid
  provider a rule.
- **Changes apply at once:** the rules are read on every check, and `appsettings.json` is reloaded
  when it changes, so there's no restart.  Settings from environment variables or user secrets are
  read at startup, as usual.

**When prices change** - or when you switch Quinn to another model:

1. Look up the model's prices per million input and output tokens on the provider's price list
   (for Claude, the pricing page in the Claude documentation), and for Claude also the cache read
   and 5-minute cache write prices.
2. Update `Prices` in the model's rule, or add a rule for a new model, with `Model` set to the
   name in `Agent:Claude:Model`, before the provider-wide rule.
3. Revisit the limits if the new prices change how far a budget goes; the arithmetic above is the
   one to redo.

Questions asked before the change keep the cost they were recorded at.

**Trying it out.**  To see a budget run out without spending much, lower one for a run, for example
from PowerShell:

```powershell
$env:Agent__Quotas__0__User__Daily = '0.01'; dotnet run --project TempHire.Server
```

One question then uses up the day, and Quinn's pane counts down to midnight UTC.

---

## Multi-tenancy

Each user belongs to a company, a **tenant**, and sees and changes only that company's data.

- **Tenants come from the email domain.**  The `Tenants` table maps an email domain to a tenant:
  `harbor.test` is Harbor Staffing, `summit.test` is Summit Talent.  Whenever a token is issued or
  refreshed, `TokenClaims` asks `TenantResolver` for the tenant of the user's email domain and
  refuses users whose domain has none.  The tenant's id is a **GUID**, not the domain, and it
  travels in the access token as the `tenant_id` claim, so requests need no lookup.
  `HttpCurrentTenant` reads it back as `ICurrentTenant`.
- **Every query is filtered.**  Every entity that belongs to a tenant implements `ITenantOwned`
  (through `AuditEntityBase`), and `TempHireDbContext` gives each of them an EF Core **global query
  filter**, `e.TenantId == CurrentTenantId`.  Breeze queries, the search projection and Quinn's
  tools all go through it; none of them mentions the tenant.  Lookup tables (states, address and
  phone types, rate types) are shared.
- **Every save is checked.**  `SaveChanges` stamps new entities with the current tenant, and
  rejects a change to, or deletion of, a row that belongs to another tenant (`403 Forbidden`).
  The filter alone would not stop that: a Breeze save names rows by key, without querying them.
- **The client never sees the tenant.**  `TenantId` is a server-only column: it is left out of the
  JSON and of the Breeze metadata (`TempHirePersistenceManager.BuildJsonMetadata`), so it is not in
  the clients' generated entity classes either.

### Query limits

A Breeze client composes its own queries, so the server bounds what one may cost, following
[Breeze's security guide](https://breeze.github.io/breeze-server-v3/guide/security).  The
tenant filter above decides *who sees what*; these limits decide *how much one query may ask
for*.

| Endpoints | Rows (`MaxTake`) | `expand` / `select` depth (`MaxDepth`) |
|---|---|---|
| Every Breeze query, unless it says otherwise (registered globally) | 1000 | 2 |
| `api/resourcemgt/StaffingResources`, the aggregate root | 1000 | 2: a resource with its addresses and their states |
| The other `api/resourcemgt` queries (addresses, phone numbers, rates, skills, work experience, the search) | 1000 | 1: an address with its type, state or resource, nothing beyond |
| `api/lookups` | 1000 | 0: no expand at all |

- **Registered once**, in `BreezeQueryLimits.AddTo` (called from `Program.cs`), so a controller
  added later is bounded whether or not its author thought about it.  An endpoint that doesn't
  return an `IQueryable` is unaffected.
- **A tighter limit goes on the controller or the action**, as its own
  `[BreezeQueryFilter(MaxDepth = 1)]`.  The filter nearest the action answers the query, and a
  limit it leaves unset comes from the global one, so the row cap stays.  `BreezeQueryLimitsTests`
  fails for an attribute that loosens a limit.
- **Beyond the limits** a query answers `400 Bad Request`, naming the path (`MaxDepth exceeded:
  Addresses.StaffingResource.PhoneNumbers`).  `MaxTake` doesn't refuse; it adds `Take(1000)`, and
  it doesn't cap the collections an `expand` brings.
- **Ordered by key.**  Every query action returns its set ordered by key (the search: by last name,
  then key), so the cap takes the same rows every time, and EF Core doesn't warn about a `Take`
  without an `OrderBy` on every query.  A client's `orderBy` replaces that order: Breeze applies
  its first term with `OrderBy`, not `ThenBy`.  A new query action should order its set too.

---

## Users and sign-in

Users are kept by **ASP.NET Core Identity**, in their own database, `TempHireIdentity`
(`TempHireIdentityDbContext`, users of type `TempHireUser`).  A user's name is their email address.

The server is its own **OAuth 2.1 authorization server**, built with
[OpenIddict](https://documentation.openiddict.com/) on top of Identity.  Every client signs the
user in the same way, with the **Authorization Code flow and PKCE**: TempHire's own client app,
Quinn's MCP connection (with the app's token), and outside MCP clients such as Claude Code.  No
client ever sees a password.

```
client app ──(1) redirect──► /connect/authorize ──(2)──► /account/login   sign-in page, cookie
     ▲                               │
     └──(3) /auth/callback?code=... ◄┘
     └──(4) POST /connect/token (code + PKCE verifier) ──► access token (30 min) + refresh token
     └──(5) Authorization: Bearer <access token> ──► /api/... (every endpoint), /mcp (via Quinn)
```

- **Signing in.**  The client sends the browser to `connect/authorize`, which sends it on to the
  server's sign-in page (`SignInController`, a Razor view in the app's look) if the user isn't
  signed in there yet.  `SignInManager` checks the password against Identity's salted hash; five
  failed attempts lock the account for five minutes.  The page sets a cookie for the server only,
  and the browser goes back to `connect/authorize`, which returns a code to the app's
  `/auth/callback`.  The app redeems it at `connect/token` with the PKCE verifier, which never left
  the browser tab.
- **Staying signed in.**  Access tokens last 30 minutes.  The client renews one shortly before it
  expires with the refresh token, which the server replaces at each use.  The server's cookie makes
  signing in again, in another tab say, a quick round trip without the sign-in page.
- **Signing out** goes through `connect/logout`, which ends the server's cookie and returns to the
  app, and so to the sign-in page.
- **What the token says.**  `TokenClaims` decides what goes into the access token, whenever one is
  issued or refreshed: the user's name and id, a `role` claim per Identity role, and the company
  (`tenant_id`, `tenant_name`) from the email domain (see [Multi-tenancy](#multi-tenancy)).  So a
  role change, or a lockout, takes effect at the next refresh.  The tokens are signed JWTs, left
  unencrypted so you can read one at [jwt.io](https://jwt.io); `api/account/me` tells the app who
  signed in.
- **Each token is for named resources** (RFC 8707).  The API (`<server>/api`) and the MCP endpoint
  (`<server>/mcp`) each accept only tokens whose audience names them (`AudienceCheck`).  The app's
  tokens name both, because Quinn passes the user's token on to `/mcp`; an MCP client's tokens
  name only `/mcp`, so they can't be used to call the Breeze API.
- **No sign-up or user management.**  The sample users and their roles are seeded
  (`SampleDataProvider`, through Identity's own password hasher); there are no screens to register
  or manage users.

| Endpoint | What it does | Where |
|---|---|---|
| `GET /account/login` | The sign-in page | `SignInController` |
| `/connect/authorize` | Sign-in check, consent, code | `AuthorizationController.Authorize` |
| `POST /connect/token` | Code or refresh token for tokens | `AuthorizationController.Exchange` |
| `/connect/logout` | Sign out | `AuthorizationController.Logout` |
| `POST /connect/register` | Dynamic client registration (RFC 7591), for MCP clients | `ClientRegistrationController` |
| `/.well-known/oauth-authorization-server`, `/.well-known/openid-configuration` | Authorization server metadata | OpenIddict |
| `/.well-known/oauth-protected-resource` | The MCP endpoint's resource metadata (RFC 9728) | MCP SDK, `Program.cs` |

### Using TempHire's MCP server from Claude Code

`/mcp` follows the [MCP authorization specification](https://modelcontextprotocol.io/specification/2025-11-25/basic/authorization),
so an MCP client needs nothing but the URL:

```
claude mcp add --transport http temphire http://localhost:5000/mcp
```

Then run `/mcp` in Claude Code and choose to authenticate TempHire.  What happens:

1. Claude Code calls `/mcp` without a token and gets `401` with a `WWW-Authenticate` header that
   points to the resource metadata, which names TempHire's server as the authorization server.
2. It reads the authorization server's metadata and **registers itself** at `connect/register`
   (dynamic client registration; OpenIddict 7 has no registration endpoint of its own, so
   `ClientRegistrationController` creates the client through OpenIddict's application manager).
3. Your browser opens the sign-in page, and then a **consent screen** that names the client and
   the host the approval goes to.  The answer is remembered for that client.
4. Claude Code gets an access token for `/mcp` only, plus a refresh token, and can call the tools
   with your identity, company and role.

A registered client gains nothing by itself: anyone may register, as MCP intends, but only for
`/mcp`, only with HTTPS or local redirect URIs, rate-limited per address, and every user still
signs in and consents.  Clients that run in a browser, such as the MCP Inspector, also need their
origin in `AllowedClientOrigins` for CORS.

### Roles

Two Identity roles, `TempHireRoles`:

| | Home | Resource Management | Add, edit, delete | Quinn's answers about the data | Change an address or phone number through Quinn |
|---|---|---|---|---|---|
| **Editor** | yes | yes | yes | yes | yes |
| **Reader** | yes | yes, read-only | no | yes | no |
| no role | yes | no | no | no | no |

- **The server enforces them, endpoint by endpoint.**  The roles are signed into the token, and
  every endpoint declares who may call it, through the policies in `TempHirePolicies`:

  | Who | Endpoints |
  |---|---|
  | Anyone | The sign-in page, `connect/authorize`, `connect/token`, `connect/logout`, `connect/register`, the metadata under `.well-known`, the client app's own files |
  | Any signed-in user | `api/account/me`; the Breeze metadata (`api/model`) and the shared lookups (`api/lookups`), which the client loads at sign-in; the validation metadata; Quinn's `api/agent/*`; connecting to `/mcp` |
  | Editor or Reader (`ReadStaffingData`) | The Resource Management workspace's queries (`api/resourcemgt`): `StaffingResources`, `StaffingResourceListItems` and the child collections; the MCP tools that read |
  | Editor (`EditStaffingData`) | `api/resourcemgt/SaveChanges`; `api/address/suggest`; the MCP address and phone number update tools |

  Anyone else gets `401` (not signed in) or `403 Forbidden` (signed in, wrong role).
- **Deny by default.**  A fallback policy requires a signed-in user for any endpoint that doesn't
  say, so a new endpoint without `[Authorize]` is closed rather than open; what must work before
  sign-in says `[AllowAnonymous]`.  `AuthorizationRulesTests` lists every controller action with
  its rule, so a new endpoint fails the tests until someone decides who may call it.
- **Checked twice where it matters.**  The save interceptor (`TempHirePersistenceManager`) refuses
  a save by anyone but an editor again, and the MCP server's filters (`McpAccessRules`) refuse a
  tool call by a user with neither role, and an address or phone number update by anyone but an editor.  They use the same `TempHirePolicies.CanEdit` and `CanRead` as the
  policies, so the rules live in one place.
- **The clients follow them**, from the roles `api/account/me` returns: they keep Resource
  Management to editors and readers, and leave out what a reader may not do.  None of that is
  security; it only keeps a client from offering what the server refuses.
- **Quinn follows them too.**  An editor and a reader get the same answers; only an editor is
  offered the tools that change an address or phone number, and Quinn's system prompt tells a reader that their
  account can only read.  A user with neither role can still chat with Quinn, about its name for
  instance, but every tool call answers "Access denied" (`McpAccessRules`, the MCP server's
  filters), and Quinn's system prompt says the user has no access, so it tells them so rather than
  guessing.  The filters apply to any MCP client, not only Quinn.
- **A role change takes effect at the next token refresh**, within 30 minutes, when `TokenClaims`
  reads the roles again.

### Adding an external provider such as Microsoft Entra ID

With TempHire's server as the authorization server, an external provider is just another way to
get past its sign-in page; the clients don't change at all.  Identity keeps external logins
(provider and key) in `AspNetUserLogins`, `TenantResolver` picks the company from the email domain,
which for Entra ID is one the company has verified, and `TokenClaims` builds the same token
whatever the sign-in.  What a provider adds:

1. **Register an application** with the provider (for Entra ID, an app registration, multi-tenant
   if several companies' directories sign in), with a redirect URI on the server such as
   `https://<server>/signin-oidc`.
2. **Add the provider's authentication scheme** in `Program.cs`, for example
   `AddOpenIdConnect("EntraId", ...)` with the authority, client id and secret, signing in to an
   external cookie (`IdentityConstants.ExternalScheme`).
3. **Add a "Sign in with Microsoft" button to the sign-in page** and two actions to
   `SignInController`: one that starts the sign-in (`Challenge` with the scheme, returning to the
   same `ReturnUrl`), and a callback that reads the external sign-in
   (`SignInManager.GetExternalLoginInfoAsync`), finds the Identity user linked to it
   (`FindByLoginAsync`), or links one by email (`AddLoginAsync`) or creates it, and then sets the
   sign-in cookie exactly as a password sign-in does.  The browser carries on to
   `connect/authorize`, and the client gets its code as usual.

---

## Validation

> Validation uses [IdeaBlade Validation](https://github.com/Breeze/ideablade-validation) 0.4.1 ([docs](https://breeze.github.io/ideablade-validation/)),
> the [`IdeaBlade.Validation`](https://www.nuget.org/packages/IdeaBlade.Validation) package on
> NuGet.  As with any 0.x version, its API may still change between minor versions.
>
> `$schema` in `TempHire.Server/Validation/validation.metadata.json` points at the library's
> schema on GitHub, pinned to the commit of the version the server uses (`v0.4.1`), so the editor
> checks the rules the package runs; move it along with the package version.  (Not a relative
> path into a client's `node_modules`: Visual Studio reports "Error loading schema" for it, and it
> leads nowhere in a clone of this repository on its own.)

The validation rules are written once, here, in two places:

- **the entities' data annotations** - `[Required]`, `[StringLength]` - which reach the clients in
  the Breeze metadata as validators;
- **the validation metadata**, `TempHire.Server/Validation/validation.metadata.json`, for the rules
  annotations cannot express: an address is a U.S. address, with a state and a ZIP code; a phone
  number is a U.S. number, in one field, written in any of the common ways - 10 digits, dashes,
  dots or spaces between its parts, the area code in parentheses, a leading 1 or +1 - and is one
  the North American Numbering Plan can have (an area code and an exchange that start with 2-9
  and aren't service codes like 411 or 911 or codes the plan reserves; 555 is allowed), and the
  clients rewrite a valid one as `(206) 555-1234` when the user leaves the field, and the save
  interceptor stores every phone number it saves that way (`PhoneNumberFormatter`, the clients'
  `formatPhoneNumber` in C#, after the rules have passed), so a save that skipped the clients'
  formatting stores the preferred format all the same; a rate is a
  valid amount, not negative, with at most two decimal places; a date of birth is neither in the
  future nor more than 123 years ago (the longest documented life is 122); a job (work experience)
  starts on or after the date of birth, or without one no more than 123 years ago, isn't in the
  future, and ends after it starts or not at all (the current job); and a staffing resource has at
  least one address and one phone number, at most one address, one phone number and one rate of
  each type, no skill twice (whatever its case, or the spaces around it), has a date of birth once
  it has a hire date, and is at least 18 years old when hired.
  The address, phone number, rate and skill rules are rules on the resource, in four groups,
  `addresses`, `phoneNumbers`, `rates` and `skills`, so that a client can pick out a group's errors (the
  `group` of a `ValidationError`) and show them above the list they are about.  "One of each type" is an
  expression over the resource's own addresses (`ADDRESS_TYPES_DIFFERENT`), not the library's
  `unique` validator: `unique` compares a value with every entity of the type in the store, so
  two resources with a Home address each would break it.  The expression calls `isUnique`, a
  helper function TempHire adds to the expressions to keep such rules readable
  (`Validation/ExpressionFunctions.cs`, registered in `Program.cs`); the clients register the
  same function in their expression scope.

The sample data a new database is seeded with passes all of them: `SampleDataTests` validates
every seeded row with the server's own rules, so a new rule that the sample data would break fails
a test rather than leaving a sample record nobody can save.

Both reach the framework the same way.  The metadata's global `breeze` validator brings in the
annotations: on the client it runs Breeze's validators, which Breeze builds from them; here it runs
the annotations themselves (`AddDataAnnotations("breeze")` in `Program.cs`).  So every rule,
annotation or not, surfaces as the same kind of `ValidationError`, on both sides.

`ValidationController` serves the metadata to the clients (`api/validation/Metadata`), which check
every rule before a save is sent.  The server checks them again when it saves
(`TempHirePersistenceManager`), against the database as it will be after the save
(`SaveValidationStore`).  Its messages name properties as the payload does (`'StateId' is
required`, `The City field is required.`).

There are no rules that a date is a date or an amount a number.  On the client, Breeze's own
validators check each property's data type.  On the server, a value that isn't one never reaches
a rule: Breeze can't read it into the entity, and the save fails with `400 Bad Request` before any
rule runs (Breeze's `UnreadableSaveBundleException`; `ABundleThatCannotBeReadIsABadRequest` in
`TempHire.Server.Tests`).  A save that can be read but breaks a rule fails with Breeze's
entity errors, as above.

### Validating the database as it will be after the save

A Breeze save bundle holds only what the client changed: the entities it added, modified or
deleted.  A resource's other addresses, its phone numbers, and the resource itself aren't in it
unless they changed too.  But a rule about related entities needs them.  "A staffing resource has
at least one address" reads the resource's addresses (`store('Address')` in the metadata), and a
save that deletes an address has to be checked against the addresses that remain.

So before it validates, the server works out which aggregates the save concerns (`SaveAggregates`)
and loads what the rules read of them (`SaveValidationStore`), both used by
`TempHirePersistenceManager`:

- **the staffing resources concerned**: the ones in the save, and the ones whose addresses, phone
  numbers, rates, skills or work experience the save adds, changes, deletes or moves to another
  resource;
- **their stored children**, of every child type, so that `store('Address')` sees all of a
  resource's addresses, not just the ones in the save;
- **with the save applied on top**: deleted rows are taken out, added and changed ones put in.

The rules then run against **the database as it will be after the save**, not as the client saw it
when it loaded the data.  That difference matters: another user may have changed or deleted records
in the meantime.  Say a resource has two addresses, and two users each delete a different one.  On
each user's screen one address remains, so both saves are valid on the client.  The first save
goes through.  The second save deletes an address that nobody else touched, so the concurrency
check below has nothing to catch.  But checked against the database, the resource would be left
with no address, and the server refuses the save.  Data integrity holds even when no single save
was wrong on its own (`ARuleBrokenByTwoUsersTogetherIsCaught` in `TempHire.Server.Tests`).

**This isn't something the validation framework does for you.**  It knows the rules, but not the
model.  To IdeaBlade Validation, `store('Address')` is a name to look up.  Which addresses belong
to which resource, which entities a save can affect, and how to load them from the database are
knowledge of TempHire's model, so `SaveAggregates` and `SaveValidationStore` are TempHire's own
code.  An AI coding assistant such as Claude can write and maintain them: it reads the rules in
`validation.metadata.json`, sees which entities they read (`store(type)`), and works out from the
model how to load them.  That's how these were written.  They name no entity types: they treat any
root and all of its children the same way, so a new rule within an aggregate needs no change, and
neither does a new aggregate.  Its children only have to say which root they belong to
(`IHasRoot<StaffingResource>` on `Address`) and have a foreign key to it; a test fails for a child
that doesn't say so (`SaveAggregatesTests`).  One thing follows from what it validates: a resource
whenever the save touches it or any of its children, but a child only when the child is in the
save.  So a rule between a resource and its children belongs on the resource, where every save
checks it.  "A job doesn't start before the date of birth" is on both sides: on the job, so the
job's From shows the error, and on the resource, which is what catches a date of birth changed on
its own (`ADateOfBirthChangedOnItsOwnIsCheckedAgainstTheStoredJobs`).  A rule that reads beyond
that, such as one comparing a resource with other resources, needs more.  When the rules change, ask the
assistant to check that the store still loads everything they read.

### Concurrency

Every entity the client can save (`AuditEntityBase`) has a `RowVersion`, an EF Core concurrency
token, as DevForce's `ConcurrencyStrategy.AutoIncrement` was in the original.  A save only updates
or deletes a row while it still has the version the client loaded.  If another user saved or deleted
it in the meantime, the whole save fails with a concurrency conflict (409) and nothing is written.
The clients tell the user so, in plain words, rather than showing the database's message: someone
else changed this data, so click Refresh to load the latest, then make the changes again and save.
The lookups (states, address, phone number and rate types) have no version: they are read-only,
and the server refuses any save that includes one.

A save that adds a record that is already stored is a conflict (409) as well, but not a concurrency
conflict: nobody changed the record.  It happens when the same save is sent twice, for example
because the first one's response was lost.  The record gets the error "This record already exists."
(`ThrowIfAlreadyStoredAsync`), and nothing is written.

### Error responses

`ApiExceptionFilter` turns exceptions into Breeze's error responses.  Messages written for the client,
such as a broken rule's or a `NotPermittedException`'s (403), are sent as they are.  Any other exception is logged, and outside
development the response only says that something went wrong: the exception's own text can name
tables, constraints and key values.  In development the response has the text and the stack trace.

A concurrency check covers the rows in the save, and validation covers the rules that read rows
outside it, as in the example above.  Neither is enough for two saves that run at exactly the same
moment, since both could read the database before either writes.  So saves of the same aggregate,
here a staffing resource with its children, take turns: each locks the root before it validates and
holds it until it commits (`SaveAggregates.LockAsync`, which refuses a save that doesn't run in a
transaction, since nothing would hold the lock).  The second then validates against what the
first wrote.  Saves of different resources don't wait for each other.  This covers every rule,
because each one is about a single resource and its children; a rule that compares resources with
each other would need more.

The serializable isolation level would close the gap too, without a lock of our own.  But it locks
the ranges of rows the validation reads, and with eight users saving different resources nonstop,
between 5% and 38% of the saves failed as deadlocks; with this lock, none did.

### Database constraints

Constraints in the database mirror the rules it can express (`TempHireDbContext.OnModelCreating`
names the rule next to each):

| Constraint | Rules |
|---|---|
| Unique indexes per resource | `ADDRESS_TYPES_DIFFERENT`, `PHONE_NUMBER_TYPES_DIFFERENT`, `RATE_TYPES_DIFFERENT`, `SKILLS_DIFFERENT` |
| Check constraints | `RATE_NOT_NEGATIVE`, `WORK_EXPERIENCE_ENDS_AFTER_START`, `DATE_OF_BIRTH_REQUIRED_WITH_HIRE_DATE`, `ADULT_WHEN_HIRED` |

The lookup tables have unique indexes too, on the names of address, phone number and rate types
(and their display names) and on the names and abbreviations of states.  No rule mirrors those: the
clients can't save lookups.

- **The user still sees the rule's message.**  When the database refuses a save, the other save's
  changes can be read, so the server validates again and reports the rule that is now broken
  (`TempHirePersistenceManager.SaveChangesCoreAsync`).
- **They are not a second set of rules for the client.**  Breeze builds its validators from the
  entities' properties and data annotations, not from indexes or check constraints.
- **Skills are compared as the rule does**, by a column the database computes: the description in
  lower case, without the spaces around it.  Breeze's metadata leaves the column out.
- **Rows can trade values in one save**, such as two addresses that swap types.  SQL Server checks
  a unique index after each `UPDATE`, so the save first takes such rows out of the index by giving
  them a negative `RowVersion` (`TempHire.Model/UniqueValueSwaps.cs`).  Breeze runs every save in
  one transaction (`TempHirePersistenceManager.SaveChangesAsync`), so one that fails undoes that too.

Some rules have no constraint.  "At least one address", "at least one phone number" and "a job
doesn't start before the date of birth" involve rows of two tables, which an index or a check
constraint can't.  For those, the lock above is what protects two saves at the same moment, and
nothing protects against a program that writes to the database without going through a save.  Rules
that compare a date with today depend on when they are checked, and the formats (ZIP code, phone
number) are left to the validation.

A migration that adds a constraint fails on a database that already has rows breaking it; correct
the rows first.

---

## Address completion

As an editor types the first line of an address, the clients suggest U.S. addresses that start that
way, and picking one fills in the street, city, state and ZIP code.  They ask the server
(`GET api/address/suggest?q=...`, editors only), which asks
[Photon](https://github.com/komoot/photon), a geocoder over OpenStreetMap data, and matches
Photon's state names to TempHire's states.

- **No API key.**  The default is komoot's public Photon server (`AddressSuggestions:BaseUrl`).
  Its maintainers welcome use within a reasonable limit and call it a demo and test service with
  no availability guarantee, which suits TempHire.  For more than that, run Photon yourself
  (GraphHopper publishes weekly data dumps) and point `BaseUrl` at it, or use a keyed service.
- **Gentle on the public server.**  The server asks only for text of three characters or more
  and caches each answer for ten minutes, in a `HybridCache`, so several users typing the same
  thing at the same moment share one request; the clients wait for a pause in the typing.  A
  failure gives no suggestions and isn't cached, and the user goes on typing.  Quinn's
  `complete_address` reports it instead: the user hears that the address service couldn't be
  reached, why (*Photon at photon.komoot.io didn't answer within 3 seconds.*), and to contact
  their administrator, rather than that no address matched.
- **When Photon is slow or down** (`AddressSuggestionsSetup`, on Microsoft.Extensions.Http.Resilience):
  a request gives up after three seconds (`AddressSuggestions:Timeout`), and once at least half of
  five or more requests within 30 seconds have failed, a circuit breaker stops asking Photon for 30
  seconds (`CircuitBreakerMinimumRequests`, `CircuitBreakerBreakDuration`), so the suggestions stop
  at once instead of every keystroke waiting out the timeout.  No retries: a late suggestion is of
  no use, the next keystroke asks again.
- **OpenStreetMap's coverage.**  Its U.S. house numbers have gaps, so some addresses come back as a
  street only, or without a ZIP code.  The server fills those gaps from what the user typed
  (`PhotonAddressSuggester`): a street gets the house number at the start of the text, and an
  address without a ZIP code gets one typed after it (*908 W Capital Way, Tacoma 98401*), but only
  if the ZIP code is in that address's state, told by its first three digits (`ZipCodeStates`):
  a ZIP code typed for Montana doesn't end up on a street in Texas.  An address Photon knows the
  number or ZIP code of keeps its own.  Every caller gets this: the
  clients' suggestions and Quinn's `complete_address` (see
  [Changing an address through Quinn](#changing-an-address-through-quinn)).  Only the Address 1
  text counts, not the form's ZIP code field, which may still hold the previous address's.  A
  suggestion fills the form; the address rules (a U.S. state, a ZIP code) still check what it
  filled.
- **The credit.**  OpenStreetMap's licence asks for "© OpenStreetMap contributors" wherever its data
  is shown: the endpoint returns it, and the clients show it under the suggestions.

Nominatim, OpenStreetMap's own geocoder, needs no key either, but its usage policy forbids
search-as-you-type on the public server.  The USPS Web Tools APIs were retired in January 2026,
and their successors need an OAuth key; Google Places needs a key and billing.

---

## The database schema

The schema is managed with **EF Core migrations**, in `TempHire.Model/Migrations/`
(`TempHire/` and `Identity/`, one set per database).  On startup, `DatabaseSetup.Prepare` applies
any pending migrations to both databases and then seeds them.  Quinn's usage table has a set of its
own, in `TempHire.Server/Migrations/QuinnUsage/`, applied to the business database right after (see
[Budgets: usage and quotas](#budgets-usage-and-quotas)).  A database created by an earlier
version of this sample with `EnsureCreated()` has no migration history; it is **dropped and
re-created**, losing its data.

> **This is not how a production application does it.**  Migrating on startup means every instance
> of the server races to change the schema, the application's database account needs the rights to
> alter it, and a bad migration takes the site down with it.  A real deployment applies migrations
> as a separate, reviewed step: a [migration bundle](https://learn.microsoft.com/ef/core/managing-schemas/migrations/applying#bundles)
> or an idempotent SQL script run by the release pipeline.  And it never drops a database it cannot
> migrate.  For a sample whose data is all seed data, both are fine.

**The full-text indexes** for Quinn's `staffing_resource_free_text_search` are not in a migration: they exist only
with [Full-Text Search](#full-text-search-optional) on, and a migration runs once per database, so
one that skipped them would never create them once the setting was turned on.  With the setting
on, `FullTextIndexes` (`TempHire.Model/FullTextIndexes.cs`) creates whatever is missing at every
start, after the migrations, as SQL: EF Core's model has no full-text indexes.  A migration that
changes `StaffingResources.Summary`, `WorkExperienceItems.Description` or either table's primary
key has to drop that index first; the next start creates it again.

**After changing an entity**, add a migration.  `dotnet-ef` is a local tool of the repository
(`dotnet-tools.json`), with the same version as the EF Core packages:

```
dotnet tool restore
dotnet ef migrations add <Name> --context TempHireDbContext --project TempHire.Model --startup-project TempHire.Server --output-dir Migrations/TempHire
```

For the identity database, use `--context TempHireIdentityDbContext` and `--output-dir Migrations/Identity`.
For Quinn's usage table, use `--context QuinnUsageDbContext --project TempHire.Server` and
`--output-dir Migrations/QuinnUsage`.

The next server start applies it.  To start over with fresh sample data, drop the database
(`dotnet ef database drop --context TempHireDbContext --project TempHire.Model --startup-project TempHire.Server`)
and restart the server.

A changed entity also changes the Breeze metadata, so each client regenerates its entity classes
from it (`npm run model` in the client; see the client's README).

### Dates

A date of birth, a hire date and a job's From and To are calendar dates, not points in time:
`DateOnly` in the entities, `date` columns, and `DateOnly` in the Breeze metadata.  The clients'
Breeze (`DataType.DateOnly`) reads `"2005-08-04"` as that day at local midnight and sends a changed
date back as `"2005-08-04"`, so a date shows as the day that was stored in every time zone.

They used to be `DateTime` (`datetime2`).  Breeze's Json.NET settings write a `DateTime` with
seven decimals and its time zone (`yyyy-MM-ddTHH:mm:ss.fffffffK`), and one read from SQL Server has
none (`DateTimeKind.Unspecified`), so the client got `"2005-08-04T00:00:00.0000000"`.  Breeze reads a
value with fractional seconds and no time zone as UTC, and the browser shows UTC midnight as the
evening before anywhere west of Greenwich: every seeded date was a day early.  A
date a client saved came back right only because it had been stored as the client's local
midnight in UTC (07:00 from Seattle).  The `DateOnlyDates` migration rounds such values to the
nearest day before changing the columns to `date`.

A property that is a point in time (`Created`, `Modified`) stays a `DateTime`, set in UTC.

**"Today" depends on where the user is.**  Quinn's system prompt has today's date, for questions
such as "who started this month?".  It must be the user's date, not the server's: at 5:30 pm on
February 28 in Seattle, it is already March 1 in UTC, where a container usually runs.

- **The client sends its time zone with each question**, as an IANA name
  (`"timeZone": "America/Los_Angeles"`), from
  `Intl.DateTimeFormat().resolvedOptions().timeZone`.  It reads it each time, so it is right after
  the user travels.  A name, not an offset from UTC: the offset changes with daylight saving time.
- **The server works out the date** from its own clock in UTC (`UserTimeZone`), so a wrong clock on
  the user's computer doesn't matter.  .NET knows the IANA names on Windows as well as on Linux.
  The clock is a `TimeProvider`, so the tests can set the time.
- **The name is the client's text, so it is checked**: its length, its characters, and that .NET
  knows it.  Anything else, or no name, gives the UTC date rather than an error.  Only the date goes
  into the prompt, never the name.

Quinn's budgets stay in UTC days: a company's users share its budget, so it has to start over at
the same moment for all of them.

Earlier versions of this sample kept the users in a `TempHireSecurity` database.  Nothing uses it
any more; drop it with `sqlcmd -S "(localdb)\MSSQLLocalDB" -Q "DROP DATABASE TempHireSecurity"` if
it is still around.

## Using a different database

The server targets SQL Server through `Microsoft.EntityFrameworkCore.SqlServer`, by default
LocalDB. To point at a real instance instead, change the two connection strings in
`TempHire.Server/appsettings.json` (or, per client, in its `server.appsettings.json`).  The
databases start out with the sample data on a new instance; nothing is copied from the old one.

To move to another provider, swap the package in `TempHire.Model.csproj` and the three
`options.UseSqlServer(...)` calls in `Program.cs`. What else in the model is SQL Server-specific:
`[Column(TypeName = "decimal(18,2)")]` on `Rate.Amount`, in `TempHireDbContext` the SQL of two
[database constraints](#database-constraints), which has a SQLite version for the tests, and Quinn's
`staffing_resource_free_text_search` with Full-Text Search on (`FREETEXTTABLE`, and the indexes of
`FullTextIndexes`); the keyword search, the default, works on any provider.

The migrations in `TempHire.Model/Migrations/` and `TempHire.Server/Migrations/` are generated for SQL Server; after switching
provider, delete them and add a new initial migration (see [The database schema](#the-database-schema)).

### Full-Text Search (optional)

Quinn's `staffing_resource_free_text_search` finds people by what their summaries and past jobs say: languages,
degrees, certifications.  How it searches depends on one setting:

```jsonc
"FreeTextSearch": {
  "UseFullTextSearch": false
}
```

- **Off, the default**: a ranked keyword search, which works on any SQL Server, LocalDB included.
  It looks for the words of the question, without common words and simple endings ("speaks" and
  "speak" both find "speaks"), and ranks people by how many it finds.  It misses other forms of a
  word ("spoke"), and can match a word inside another.  The first time Quinn searches this way in a
  conversation, they tell the user that the database doesn't support full-text search, so the
  answer may not be as good, and that a full SQL Server instance with Full-Text Search installed
  gives better answers.
- **On**: SQL Server Full-Text Search (`FREETEXTTABLE`), which matches the forms of each word and
  ranks the matches by relevance.  The server creates the full-text catalog and indexes at startup,
  after the migrations, if they are missing (`FullTextIndexes`), so the setting can be turned on
  for an existing database.  On an instance without Full-Text Search, the server stops at startup
  and says so.  The first time Quinn searches this way in a conversation, they tell the user that
  they used SQL Server's full-text search.

The tool doesn't read the setting: `Program.cs` does, and registers the search it asks for
(`StaffingResourceKeywordSearch` or `StaffingResourceFullTextSearch`, in
`TempHire.Server/FreeTextSearch/`) as the tool's `IStaffingResourceFreeTextSearch`.  The setting
says what the database can do, so it is meant for every entity's free-text search: a later
workspace's entity gets an interface and two searches of its own, registered the same way, and can
share `SearchWords`, the keyword searches' handling of words.

Which instances have Full-Text Search: SQL Server Developer, Standard and Enterprise Editions, with
the "Full-Text and Semantic Extractions for Search" feature checked in setup; **SQL Server 2025
Express**, which includes what used to be Express with Advanced Services; and, before 2025, SQL
Server Express *with Advanced Services* only.  LocalDB never has it, nor does the default Linux
container image (`mssql/server`) without the `mssql-server-fts` package.  To check an instance:
`SELECT SERVERPROPERTY('IsFullTextInstalled')` returns 1.

To turn it on, point the connection strings at such an instance and set the option, in
`appsettings.json`, a client's `server.appsettings.json`, or on the command line:

```
dotnet run --project TempHire.Server -- --FreeTextSearch:UseFullTextSearch=true
```

## Configuration

| Setting | Where | Notes |
|---|---|---|
| `ConnectionStrings:TempHire` | `appsettings.json` | Business data |
| `ConnectionStrings:TempHireIdentity` | `appsettings.json` | Users (ASP.NET Core Identity) — a separate database, as in the original |
| `OAuth:SigningCertificate`, `OAuth:EncryptionCertificate` (`Path`, `Password`) | secret store or environment | OpenIddict's token keys, as PFX files.  **Required outside Development**, where the server won't start without them; in Development it uses development certificates in the current user's store instead.  Self-signed is fine; the signing key needs DigitalSignature, the encryption key KeyEncipherment (`Auth/OAuthCertificates.cs`) |
| `OAuth:Origins` | `appsettings.json` (optional) | The server's public origins, which name the token audiences; defaults to the URLs it listens on.  Set it behind a proxy |
| `AllowedClientOrigins` | `appsettings.json` | CORS allow-list for the client's dev server, and where the app's OAuth redirect URIs may point |
| `FreeTextSearch:UseFullTextSearch` | `appsettings.json` | `false` (default): Quinn's `staffing_resource_free_text_search` searches by keyword, on any SQL Server.  `true`: SQL Server Full-Text Search, on an instance that has it; see [Full-Text Search (optional)](#full-text-search-optional) |
| `AddressSuggestions:BaseUrl` | `appsettings.json` | The Photon server for [address completion](#address-completion); komoot's public one by default |
| `Agent:Provider` | `appsettings.json`, or user secrets via `Set-ClaudeApiKey.ps1` | `Ollama` (default) or `Claude` |
| `Agent:Ollama:*`, `Agent:Claude:Model` | `appsettings.json` | Endpoint, model names, and Ollama's context window (`ContextLength`); see [Ollama or Claude](#ollama-or-claude) |
| `Agent:Claude:ApiKey` | user secrets, via `Set-ClaudeApiKey.ps1` | **Never in `appsettings.json`** |
| `Agent:MaxToolCalls` | `appsettings.json` | Tool-calling rounds per question |
| `Agent:Quotas` | `appsettings.json` | Per model: prices, and dollar limits per user and company per day, week and month; see [Budgets: usage and quotas](#budgets-usage-and-quotas) |
| Any of these, per client | `server.appsettings.json` in the client repository's root | Overrides `appsettings.json` and the launch profile's URL; see [In a client repository](#in-a-client-repository) |

## Layout

```
temphire.server/
├── TempHire.slnx
├── docs/                      # architecture diagrams: TempHire's C4 model, Quinn's architecture
├── dotnet-tools.json          # dotnet-ef
├── Set-ClaudeApiKey.ps1       # stores the Claude API key in user secrets
├── TempHire.Model/            # POCO entities, DbContexts, sample data
│   ├── Entities/              # ← DomainModel/, plus Tenant
│   ├── Identity/              # ASP.NET Core Identity user and DbContext (← Security/)
│   ├── Migrations/            # EF Core migrations, one folder per database
│   ├── Projections/           # ← DomainModel/Projections/
│   ├── SampleData/            # ← DomainServices/SampleData/, plus generated people
│   ├── DatabaseSetup.cs       # migrates and seeds on startup
│   ├── FullTextIndexes.cs     # the full-text indexes, created on startup with Full-Text Search on
│   ├── TempHireDbContext.cs   # the staffing data, tenant filters
│   └── UniqueValueSwaps.cs    # lets rows trade unique values in one save
├── TempHire.Server/
│   ├── Controllers/
│   │   ├── ModelController.cs    # the Breeze metadata
│   │   ├── LookupsController.cs  # the lookups, loaded at sign-in (AllTypes)
│   │   ├── ResourceMgtController.cs  # the Resource Management workspace: queries, search, SaveChanges
│   │   ├── ValidationController.cs  # the validation metadata
│   │   ├── AccountController.cs  # me: who the token belongs to
│   │   ├── AuthorizationController.cs  # OAuth: authorize, token, logout
│   │   ├── ClientRegistrationController.cs  # OAuth: MCP clients register
│   │   ├── SignInController.cs   # the sign-in page
│   │   ├── AgentController.cs    # Quinn: info / chat, with the budget check
│   │   └── UsageController.cs    # Quinn's usage and budgets for the signed-in user
│   ├── Agent/                 # Quinn: persona, chat client factory, agent
│   │   └── Usage/             # budgets: quota rules, usage table and its DbContext, store
│   ├── Migrations/QuinnUsage/ # the usage table's migrations
│   ├── FreeTextSearch/        # staffing_resource_free_text_search's keyword and full-text searches; Program.cs registers one per FreeTextSearch:UseFullTextSearch
│   ├── Mcp/                   # MCP server tools, named staffing_resource_...: StaffingResourceTools (read), AddressUpdateTools, PhoneNumberUpdateTools (editors)
│   ├── PhoneNumbers/          # PhoneNumberFormatter: (206) 555-1234, for the save and Quinn
│   ├── Persistence/
│   │   ├── TempHirePersistenceManager.cs   # ← DomainModel/SaveInterceptor.cs
│   │   ├── SaveAggregates.cs        # the aggregates a save concerns, and their lock
│   │   └── SaveValidationStore.cs   # what the save-time rules read from the database
│   ├── Validation/            # validation.metadata.json
│   ├── Auth/                  # OAuth settings and clients, token claims, audience check, current tenant
│   ├── Swagger/               # Swagger UI and the OpenAPI document, in Development
│   ├── Views/                 # the sign-in and consent pages
│   └── Program.cs
└── TempHire.Server.Tests/     # saves, rules, sample data, queries, who may call what, budgets, Swagger
```

The `←` marks name what each part replaces in the original WPF version, in the
[Punch repository](https://github.com/IdeaBlade/Punch/tree/master/Samples/TempHire); every ported
file carries a doc comment naming the file it came from.

## Working on it with an AI assistant

Changing this server, or building one like it? [IdeaBlade
docs](https://github.com/Breeze/ideablade-docs), from the same team, is an MCP server that gives AI
coding assistants such as Claude Code the current documentation and code of Breeze 3, the Breeze
.NET server, IdeaBlade Validation and TempHire itself, all three repositories. Assistants mostly
remember Breeze 1.x and 2.x, and nothing of IdeaBlade Validation; with it, they look up the current
API, and find the TempHire file that already does what they are about to write, as short passages
with their source and a link.

You run it yourself, in one Docker container, and a Claude Code plugin adds the skill that tells
Claude to look things up before writing code. The Breeze 3 docs [set it up in three
steps](https://breeze.github.io/breeze-client-v3/guide/ai-assistants#set-it-up-with-claude-code).

It is not TempHire's own MCP server, which is Quinn's and lets an MCP client work with TempHire's
data ([using it from Claude Code](#using-temphires-mcp-server-from-claude-code)).

## Known gaps

- **Migrations run on startup**, and a database without migration history is dropped; see
  [The database schema](#the-database-schema).
- **An access token is valid until it expires**, up to 30 minutes, even after signing out: the API
  checks its signature, not the token store.  Signing out ends the server's sign-in cookie, and a
  refresh token stops working once its consent (authorization) is revoked.  OpenIddict's
  `EnableTokenEntryValidation` would check every request against the store instead.
- **Registered MCP clients are never cleaned up.**  Each dynamic registration adds a row to
  `OpenIddictApplications`; there is no expiry or admin screen yet.
- **No Client ID Metadata Documents.**  The newest MCP specification prefers them to dynamic
  registration.  OpenIddict 8 plans both; this server offers dynamic registration only.
- **Quinn's budgets are configuration only.**  There is no screen to change a company's budget or
  the prices, and prices must be updated by hand when the provider changes them; see
  [Budgets: usage and quotas](#budgets-usage-and-quotas).  Budgets start over at midnight UTC, not in
  the company's time zone, and a budget can be overrun by the questions under way when it runs out.
- **Quinn's questions wait in one server's memory.**  While a tool waits for the user's answer
  (an address to pick, a change to confirm), the question is held by the server instance that is
  streaming Quinn's answer (`QuinnQuestions`), and the answer must reach that instance.  TempHire
  runs one; several behind a load balancer would need session affinity for `api/agent`, or a
  shared store.  The MCP tools themselves keep nothing between calls.
- **Search has no paging.** `StaffingResourceListItems` returns every match, exactly as
  `StaffingResourceSearchService.Simple` did, up to the 1000-row cap
  ([Query limits](#query-limits)); a search with more matches shows the first 1000 by last name,
  and nothing tells the user there were more.
- **The `.sdf` sample databases are not migrated.** The seed data is re-created from the ported
  `SampleDataProvider`, so the original nine people keep their ids (in Harbor Staffing), but any
  data you added to the old SQL Compact files does not come across.

## Credits

The OAuth logo on the sign-in and consent pages (`Views/Shared/_OAuthMark.cshtml`) is by Chris
Messina, [CC BY-SA 3.0](https://creativecommons.org/licenses/by-sa/3.0/), from
[oauth.net](https://oauth.net/).
