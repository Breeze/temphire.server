# Quinn's architecture

Quinn is TempHire's AI assistant: it answers questions about the signed-in user's company's
staffing data, and lets an editor change an existing address or phone number.  This page opens up the *Quinn*
component of [TempHire's C4 model](ARCHITECTURE.md): Quinn's components (C4 level 3), the flow of
a question and of a change (dynamic views, drawn as sequence diagrams), and why it is built this
way.  The README's [Quinn, the assistant](../README.md#quinn-the-assistant) describes each part in
more detail.

**For developers working on Quinn, and for anyone reviewing how an AI agent is given access to
business data**: where the model sits, what it can reach, and what holds whatever the model asks
for.

**Contents**

- [Components](#components)
  - [The agent side](#the-agent-side)
  - [The MCP side](#the-mcp-side)
- [A question](#a-question)
- [A change](#a-change)
- [Why it's built this way](#why-its-built-this-way)

---

## Components

Quinn has two halves, joined by MCP over HTTP: an **agent**, which talks to the client and the
model, and an **MCP server** at `/mcp`, which holds the tools.  Both run in the TempHire server.
The agent calls the MCP server like any other MCP client would, with the signed-in user's own
access token, so the MCP endpoint is the one security boundary between the model and the data.

### The agent side

```mermaid
%%{init: {"c4": {"c4ShapeMargin": 60, "diagramMarginX": 20}}}%%
C4Component
  title Quinn - the agent side

  ContainerDb(business, "Business database", "SQL Server", "QuinnUsage table")
  Container(spa, "Angular or React client", "Chat pane", "Sends the conversation, shows the streamed answer, links the people it names, answers questions")

  Container_Boundary(server, "TempHire server") {
    Component(budgets, "Usage and budgets", "QuinnUsageStore, QuinnQuotaRule", "Dollar budgets per user and per company, per day, week and month, per model")
    Component(agentApi, "Agent API", "AgentController, UsageController", "api/agent/info, chat (NDJSON stream), answer; api/usage")
    Component(questions, "Waiting questions", "QuinnQuestions, in memory", "A tool's question until its user answers, up to 10 minutes")
    Component(chat, "Chat client", "ChatClientFactory: IChatClient with function invocation", "Claude, with prompt caching, or Ollama; at most Agent:MaxToolCalls rounds")
    Component(agent, "QuinnAgent", "Microsoft.Extensions.AI, MCP C# SDK client", "System prompt (QuinnPersona); MCP client with the user's token; streams text, people, questions, saves")
    Component(mcp, "MCP server at /mcp", "MCP C# SDK", "Quinn's tools: see the MCP side")
  }

  Boundary(services, "External service") {
    System_Ext(model, "Language model", "Claude (Anthropic API) or Ollama")
  }

  Rel(spa, agentApi, "Conversation, answers", "HTTPS, user's token")
  Rel(agentApi, budgets, "Checks, records")
  Rel(agentApi, questions, "The user's answer")
  Rel(agentApi, agent, "Asks")
  Rel(agent, mcp, "Lists, calls tools", "MCP over HTTP")
  Rel(agent, chat, "Messages and tools")
  Rel(agent, questions, "Waits for the answer")
  Rel(chat, model, "Chat with tool calls", "HTTPS (Ollama: HTTP)")
  Rel(budgets, business, "Usage rows", "EF Core")

  UpdateRelStyle(spa, agentApi, $offsetY="-65")
  UpdateRelStyle(agentApi, budgets, $offsetX="-30", $offsetY="-10")
  UpdateRelStyle(agentApi, questions, $offsetX="-45", $offsetY="-10")
  UpdateRelStyle(agentApi, agent, $offsetX="5")
  UpdateRelStyle(agent, mcp, $offsetX="-40", $offsetY="-30")
  UpdateRelStyle(agent, chat, $offsetX="-50", $offsetY="-10")
  UpdateRelStyle(agent, questions, $offsetX="10", $offsetY="-15")
  UpdateRelStyle(chat, model, $offsetX="10")
  UpdateRelStyle(budgets, business, $offsetX="5", $offsetY="-25")
  %% One boundary per row: with more, Mermaid splits the screen width between them
  UpdateLayoutConfig($c4ShapeInRow="3", $c4BoundaryInRow="1")
```

- **The client keeps the conversation**, sends it whole with each question to
  `POST api/agent/chat`, and gets the answer as newline-delimited JSON: `text` pieces, the
  `people` the tools returned, `input` (a question for the user), `saved` (what a tool saved) and
  `done`.  The server keeps no chat state, and the system prompt is the server's alone.
- **`AgentController`** checks the budgets before a question (a used-up budget answers 429 with
  `Retry-After`) and records the question's tokens and cost when the answer ends, however it ends.
  A Claude call that was stopped or failed is charged an estimate (`TokenTally`).
- **`QuinnAgent`** builds the system prompt from `QuinnPersona` (company, user, the date in the
  user's time zone, what their role allows), connects to `/mcp` with the user's token, lists the tools the user may use, and runs
  the model through Microsoft.Extensions.AI.  `ChatClientFactory` builds the `IChatClient` for the
  configured provider with automatic function invocation, so the tool loop runs in the server.
  The rest of the agent doesn't know which model it has.
- **Links to people** come from the tool results, not the model: `ToolResultPeople` picks the
  people (name and id) out of the tool results, and the client turns those names in the answer
  into links.  A name the model gets wrong, or invents, stays plain text.
- **Budgets** are in US dollars, from the token counts the model reports (cache reads and writes
  priced separately), in a `QuinnUsage` row per company, user, model and UTC day.  See
  [Budgets: usage and quotas](../README.md#budgets-usage-and-quotas).

### The MCP side

```mermaid
%%{init: {"c4": {"c4ShapeMargin": 60, "diagramMarginX": 20}}}%%
C4Component
  title Quinn - the MCP side

  Component(agent, "QuinnAgent", "MCP client", "With the signed-in user's token")
  System_Ext(mcpClient, "External MCP client", "e.g. Claude Code, with a token for /mcp only")
  System_Ext(photon, "Photon", "Geocoder")

  Container_Boundary(server, "TempHire server") {
    Component(tokens, "Token checks", "OpenIddict validation, AudienceCheck", "A valid token issued for /mcp, else 401 pointing at the resource metadata")
    Component(mcp, "MCP server at /mcp", "MCP C# SDK, streamable HTTP, stateless", "McpAccessRules: Editor or Reader to call tools; update tools listed and callable for editors only")
    %% The empty, invisible cells (gap...) leave room, so that no line runs through a box
    Component(gapTools, "", "", "")
    Component(read, "Read tools", "StaffingResourceTools, EF Core LINQ", "staffing_resource_search, staffing_resource_get, staffing_resource_list_skills, staffing_resource_rate_statistics, staffing_resource_count_by_location, staffing_resource_search_work_history, staffing_resource_free_text_search")
    Component(write, "Address update tools", "StaffingResourceChoiceTools, AddressUpdateTools, McpUserInput", "staffing_resource_choose first (the user picks or confirms the person), then complete_address, staffing_resource_choose_address, staffing_resource_update_address; the user picks and confirms by elicitation")
    Component(writePhone, "Phone number update tools", "PhoneNumberUpdateTools, PhoneNumberFormatter", "After staffing_resource_choose: format_phone_number, staffing_resource_choose_phone_number, staffing_resource_update_phone_number; the new number checked with the phone number rules and written as (206) 555-1234 first")
    Component(gapData, "", "", "")
    Component(dbctx, "Tenant-filtered data access", "TempHireDbContext", "Global query filter on the token's tenant")
    Component(save, "Save interceptor", "TempHirePersistenceManager", "Editor check, audit, row version, validation, as for any client save; phone numbers as (206) 555-1234")
  }

  Boundary(data, "Business data") {
    Container(gapBusiness, "", "", "")
    ContainerDb(business, "Business database", "SQL Server")
  }

  Rel(write, dbctx, "Reads the address")
  Rel(agent, tokens, "MCP requests", "HTTP, bearer token")
  Rel(mcpClient, tokens, "MCP requests", "HTTP, bearer token")
  Rel(tokens, mcp, "Authenticated user")
  Rel(mcp, write, "Editors")
  Rel(mcp, writePhone, "Editors")
  Rel(mcp, read, "Readers and editors")
  Rel(read, dbctx, "LINQ queries")
  Rel(write, save, "Saves after the user confirms", "Breeze save bundle")
  Rel(writePhone, dbctx, "Reads the phone number")
  Rel(writePhone, save, "Saves after the user confirms", "Breeze save bundle")
  Rel(save, dbctx, "Writes")
  %% Rel_Back draws the line from the other end, so that it bends away from the boxes between
  Rel_Back(photon, write, "Completes the new address", "HTTPS")
  Rel(dbctx, business, "SQL", "EF Core")

  UpdateRelStyle(write, dbctx, $offsetX="-108", $offsetY="-42")
  UpdateRelStyle(agent, tokens, $offsetX="5", $offsetY="-35")
  UpdateRelStyle(mcpClient, tokens, $offsetX="15", $offsetY="25")
  UpdateRelStyle(tokens, mcp, $offsetX="-45", $offsetY="-10")
  UpdateRelStyle(mcp, write, $offsetX="5")
  UpdateRelStyle(mcp, writePhone, $offsetX="-5")
  UpdateRelStyle(mcp, read, $offsetX="10", $offsetY="15")
  UpdateRelStyle(read, dbctx, $offsetY="10")
  UpdateRelStyle(write, save, $offsetX="-5")
  UpdateRelStyle(writePhone, dbctx, $offsetX="-140", $offsetY="-3")
  UpdateRelStyle(writePhone, save, $offsetX="5")
  UpdateRelStyle(save, dbctx, $offsetX="-10", $offsetY="-10")
  UpdateRelStyle(photon, write, $offsetX="10", $offsetY="50")
  UpdateRelStyle(dbctx, business, $offsetX="10")
  UpdateElementStyle(gapTools, $bgColor="transparent", $borderColor="transparent", $fontColor="transparent")
  UpdateElementStyle(gapData, $bgColor="transparent", $borderColor="transparent", $fontColor="transparent")
  UpdateElementStyle(gapBusiness, $bgColor="transparent", $borderColor="transparent", $fontColor="transparent")
  %% One boundary per row: with more, Mermaid splits the screen width between them
  UpdateLayoutConfig($c4ShapeInRow="3", $c4BoundaryInRow="1")
```

- **One endpoint for every MCP client.**  `/mcp` is mapped with `RequireAuthorization()` and
  accepts only tokens issued for it.  Quinn's agent and an outside client such as Claude Code go
  through the same checks and the same filters; the outside client signs the user in itself
  (dynamic client registration, sign-in, consent).  See
  [Using TempHire's MCP server from Claude Code](../README.md#using-temphires-mcp-server-from-claude-code).
- **The read tools query with EF Core LINQ, not SQL**, through the same `TempHireDbContext` as
  Breeze, so the tenant filter applies to them as to everything else.  The model fills in a tool's
  parameters (a name, a skill, a state); it never writes a query.
- **The address and phone number update tools** are the only ones that change data, and only an
  existing address's street, city, state and ZIP code, or an existing phone number's number.  They
  check the user's role, the rows' tenant, that the address or phone number belongs to the person,
  and the validation rules, and they save through the same save interceptor as a client's save.
  The phone number tools need no outside service, and start with the new number: they check it
  with the phone number rules and write it as `(206) 555-1234`, as the clients and the save
  interceptor do, before the user is asked which phone number to change.  See
  [Changing an address through Quinn](../README.md#changing-an-address-through-quinn) and
  [Changing a phone number through Quinn](../README.md#changing-a-phone-number-through-quinn).
- **Stateless.**  Each MCP request carries the user's token and gets fresh tool instances with
  that request's tenant-filtered context.  A tool that needs the user's answer answers its call
  with the question; the client calls again with the answer (multi round-trip requests, MCP's
  `2026-07-28` revision).

## A question

*"Who knows SQL?"*, asked by a reader or an editor.  The dynamic view as a sequence diagram:

```mermaid
sequenceDiagram
  autonumber
  actor U as User
  participant C as Client<br/>(chat pane)
  participant A as AgentController
  participant Q as QuinnAgent
  participant L as Language<br/>model
  participant M as MCP server<br/>/mcp
  participant T as StaffingResourceTools
  participant D as TempHire<br/>DbContext

  U->>C: Who knows SQL?
  C->>A: POST api/agent/chat<br/>(user's token)
  A->>A: Budgets left?<br/>(else 429)
  A->>Q: Ask, with the token,<br/>company and roles
  Q->>M: Connect, list tools<br/>(user's token)
  M->>M: Token for /mcp?<br/>Tools for the role
  M-->>Q: The tools for<br/>the user's role
  Q->>L: System prompt,<br/>conversation, tools
  L-->>Q: staffing_resource_search<br/>(skill: SQL)
  Q->>M: tools/call<br/>(user's token)
  M->>M: Editor or Reader?
  M->>T: Search by skill
  T->>D: LINQ query
  D->>D: WHERE TenantId =<br/>the token's tenant
  D-->>T: Only this<br/>company's rows
  T-->>Q: People: names, ids
  Q-->>C: people line
  Q->>L: The tool result
  L-->>Q: The answer, streamed
  Q-->>C: text lines, done
  A->>A: Record tokens<br/>and cost
  C->>U: The answer, names<br/>linked to records
```

- **Steps 5-6 and 10-11**: the agent has no access of its own.  It calls `/mcp` with the user's
  token, so the tools run with that user's identity, company and role; the model never sees the
  token or the tenant.
- **Steps 14-15**: the tenant is added by the data access layer, not by the tool and not by the
  model.  Nothing the model passes can reach another company's rows.
- **Step 17**: the people the answer may link to come from the tool result, so a link always leads
  to a record the user may see.
- **Several tool calls**: the model may call more tools before it answers (steps 9-18 again), up
  to `Agent:MaxToolCalls` rounds.

## A change

*"Change Ann Lee's home address to 908 W Capital Way, Tacoma"*, asked by an editor.  The budget
check, the connection and the token checks are as in the question above (steps 3 and 5-7) and
left out here, and so is each tool result going back to the model; for an editor the tool list
includes `staffing_resource_choose`, the three address update tools and the three phone number
update tools.  Every change starts with `staffing_resource_choose`: several people of that name,
and the user picks one; one who matches only part of the name (*Nancy*), and the user confirms
them; a full name that fits one person, as here, asks nothing.  Only then does Quinn ask for the
new address or number, if the user hasn't given it.  A phone number change goes much the same way,
but after the person comes `format_phone_number`, which checks and formats the new number in the
server, with no call to Photon; only a valid number goes on to `staffing_resource_choose_phone_number`,
which asks the user which phone number if needed.

```mermaid
sequenceDiagram
  autonumber
  actor U as Editor
  participant C as Client<br/>(chat pane)
  participant A as AgentController
  participant Q as QuinnAgent<br/>(MCP client)
  participant L as Language<br/>model
  participant W as Update tools<br/>(/mcp)
  participant P as Photon
  participant S as TempHire<br/>PersistenceManager

  U->>C: Change Ann Lee's home<br/>address to ...
  C->>A: POST api/agent/chat<br/>(user's token)
  A->>Q: Ask
  Q->>L: System prompt,<br/>conversation, tools
  L-->>Q: staffing_resource_choose<br/>(Ann Lee)
  Q->>W: tools/call
  Note over W: StaffingResourceChoiceTools.<br/>One person of that full name:<br/>no question
  W-->>Q: The person's id
  L-->>Q: complete_address<br/>(908 W Capital Way, Tacoma)
  Q->>W: tools/call<br/>(AddressUpdateTools from here)
  W->>P: Search
  P-->>W: One match<br/>(several: the user picks)
  Note over W: No house number or ZIP code<br/>from Photon: the typed ones<br/>(the ZIP code if in the same state)
  W-->>Q: The completed address
  L-->>Q: staffing_resource_choose_address
  Q->>W: tools/call
  Note over W: One home address: no question.<br/>None named, or several: the user picks, as below
  W-->>Q: The address id
  L-->>Q: staffing_resource_<br/>update_address
  Q->>W: tools/call
  W->>W: Editor? Tenant?<br/>The person's address?<br/>Validation rules?
  W-->>Q: Input required: confirm,<br/>with a protected request state
  Q-->>C: input line:<br/>Confirm or Cancel
  C->>U: Update Ann Lee's address?<br/>Current ..., New ...
  U->>C: Confirm
  C->>A: POST api/agent/answer
  A-->>Q: The answer,<br/>through QuinnQuestions
  Q->>W: tools/call again, with the<br/>answer and request state
  W->>W: Same question, user,<br/>address? Within 15 min?
  W->>S: Save bundle:<br/>the changed address
  S->>S: Editor, entity type, audit,<br/>row version, validation, tenant
  S-->>W: Saved
  W-->>Q: updated, changed
  Q-->>C: saved line,<br/>from the tool result
  C->>C: Reloads what<br/>shows the person
  Q->>L: The tool result
  L-->>Q: Done: the new address
  Q-->>C: text lines, done
```

- **Steps 8-12: the new address before the address to change.**  `complete_address` comes before
  `staffing_resource_choose_address`, as `format_phone_number` does for phone numbers: an address Photon
  can't complete, or a Photon that is down, ends the change before the user has picked which
  address.
- **Steps 11-12: Photon's gaps are filled from what the user typed.**  OpenStreetMap's U.S. house
  numbers have gaps, so a match may be only the street, or have no ZIP code.  It then gets the
  house number the user gave first, and a ZIP code they gave after it if that ZIP code is in the
  match's state, so "908 W Capital Way, Tacoma" completes to that house, not to the street.  The address service does this
  (`PhotonAddressSuggester`), not the tool, so the address form's completion fills the same gaps
  from what the editor types into Address 1.  See
  [Address completion](../README.md#address-completion).
- **Steps 10-12: Photon down isn't "no match".**  If Photon doesn't answer in time, answers with an
  error, or the circuit breaker has stopped asking it, `complete_address` returns
  `serviceUnavailable` with the reason (*Photon at photon.komoot.io didn't answer within 3
  seconds.*), and its message tells the model to pass that on and send the user to their
  administrator, not to ask them to check the address.
- **Steps 19-25: the user answers, not the model.**  The confirmation is an
  [MCP elicitation](https://modelcontextprotocol.io/specification/2025-11-25/client/elicitation):
  the tool asks the user through the MCP client in the middle of its call.  `QuinnAgent`'s
  elicitation handler puts the question in the answer stream and waits in `QuinnQuestions` for the
  user's click, which only that user can give, once, within 10 minutes.  The model sees only the
  tool's result, so it can't confirm for the user, and neither can text in the data it reads.
  The choices (which address, which of several Photon matches) go the same way.  The agent calls
  the tool again with the access token the answer was posted with, as the first one may have
  expired while the question was open.
- **Step 26: an answer counts only for its question.**  The request state is the question's
  fingerprint (the person, the address, its row version and the new values), protected with
  ASP.NET Core Data Protection for that user for 15 minutes (`McpUserInput`).  A client can't
  answer a question it was never asked, and an address changed in the meantime is asked about
  again.
- **Steps 18 and 28: checked twice.**  The tool checks the role, the tenant, the person and the
  validation rules before it asks, so the user is never asked to confirm a change that can't be
  saved; the save interceptor checks them again on the write, and the row version turns a change
  someone else made meanwhile into a conflict that saves nothing.
- **Step 31: what was saved comes from the tool, not the model.**  `ToolResultChanges` reads it
  from the tool result's `changed` list as soon as the tool returns, so a later question in the
  same model response doesn't hold it up.  The client refreshes what it shows, and keeps each
  change's summary with the answer, so the next question's conversation says what was saved.
- **Cancel** at any question ends the tool call with "Nothing was changed", and the model says so.

## Why it's built this way

- **The server enforces tenant isolation and roles, not the model.**  The agent calls the MCP
  server with the user's own token, which names their company and roles; the tenant filter in
  `TempHireDbContext` confines every query and write, and the roles are checked by the MCP
  server's filters and again in the tools and the save interceptor.  The system prompt tells the
  model what the user may do, so it answers helpfully, but nothing depends on the model obeying
  it: a prompt injection in the data, or a wrong tool argument, still meets the same checks.
- **One security boundary, the MCP endpoint.**  Calling its own server over HTTP costs a little,
  but the agent then has no access path the MCP endpoint doesn't check, and outside MCP clients
  get exactly the same rules.  Their tokens are for `/mcp` only, so they can't call the Breeze API.
- **The user confirms every change.**  Changing data is limited to one narrow operation, and the
  confirmation is an elicitation answered by the user in the client, tied to the exact change by a
  protected request state.  A client that can't ask the user gets a refusal, not a change.
- **Costs are budgeted per user and per company.**  Every question is checked against daily,
  weekly and monthly dollar budgets, for the user and for the company, before it starts; the
  company's monthly limit is the budget, the others keep one day or one user from using it up.
  Prompt caching (Claude) cuts the cost of the repeated system prompt and tools.  A local model
  through Ollama costs nothing, and its usage is still counted.
- **The model is replaceable.**  Microsoft.Extensions.AI's `IChatClient` hides the provider, so
  Claude and a local Ollama model get the same system prompt, the same tools and the same data;
  switching is a setting (`Agent:Provider`).  See [Ollama or Claude](../README.md#ollama-or-claude).
- **Facts the client shows come from tool results, not from the model's text**: the people it
  links to and the changes it refreshes.  The model's text is shown as its answer, with the note
  that Quinn can make mistakes.

What this design leaves open is listed in the README's [Known gaps](../README.md#known-gaps): a
question waiting for the user is held in one server's memory, and budgets start over at midnight
UTC.
