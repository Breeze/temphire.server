# TempHire's architecture (C4 model)

TempHire's architecture as a [C4 model](https://c4model.com): the system in its surroundings
(level 1), the deployable parts it is made of (level 2), and the components inside the server
(level 3).  Quinn, the AI assistant, has a page of its own, with its components and the flow of a
question and of a change: [Quinn's architecture](QUINN-ARCHITECTURE.md).

Every element below exists in the code of this repository or of the two clients; the names in the
descriptions are the classes and endpoints that implement it.  The [README](../README.md)
describes each part in detail, and the diagrams link to its sections in the text.

**Contents**

- [Level 1: System context](#level-1-system-context)
- [Level 2: Containers](#level-2-containers)
- [Level 3: Components of the server](#level-3-components-of-the-server)
  - [Who may call what](#who-may-call-what)
- [Keeping the diagrams true](#keeping-the-diagrams-true)

---

## Level 1: System context

**For anyone new to TempHire** - a product owner, a new developer, a security reviewer starting
out: who uses it, and what it depends on outside itself.

```mermaid
%%{init: {"c4": {"c4ShapeMargin": 70, "diagramMarginX": 20}}}%%
C4Context
  title TempHire - system context

  Person(editor, "Editor", "Works for a staffing company, a tenant, and sees only its data. Adds, changes and deletes staffing resources; asks Quinn; can have Quinn change an address or phone number")
  Person(reader, "Reader", "Works for a staffing company, a tenant, and sees only its data. Looks up staffing resources and asks Quinn; changes nothing")
  System_Ext(mcpClient, "External MCP client", "e.g. Claude Code, used by an Editor or Reader, who signs in to TempHire")

  System_Ext(model, "Language model", "Claude through the Anthropic API, or a local model through Ollama")
  System(temphire, "TempHire", "Manages a staffing company's staffing resources: people, addresses, phone numbers, rates, skills, work history. Includes Quinn, an AI assistant")
  System_Ext(photon, "Photon", "komoot's public geocoder over OpenStreetMap data")

  Rel(editor, temphire, "Uses", "Browser")
  Rel(reader, temphire, "Uses", "Browser")
  Rel(mcpClient, temphire, "Calls Quinn's tools", "MCP, OAuth 2.1")
  Rel(temphire, model, "Asks, with the tools it may call", "HTTPS (Ollama: HTTP)")
  Rel(temphire, photon, "Completes U.S. addresses", "HTTPS")

  UpdateRelStyle(editor, temphire, $offsetX="-20", $offsetY="20")
  UpdateRelStyle(reader, temphire, $offsetX="10")
  UpdateRelStyle(mcpClient, temphire, $offsetX="15", $offsetY="25")
  UpdateRelStyle(temphire, model, $offsetX="-95", $offsetY="50")
  UpdateRelStyle(temphire, photon, $offsetX="-65", $offsetY="50")
  UpdateLayoutConfig($c4ShapeInRow="3", $c4BoundaryInRow="1")
```

- **Users belong to a company, a tenant**, taken from their email domain (`harbor.test` is Harbor
  Staffing), and see only that company's data.  Their role decides what they may do: an
  **Editor** may change data, a **Reader** may only look.  A user with neither role can sign in,
  but sees no data.  See [Multi-tenancy](../README.md#multi-tenancy) and [Roles](../README.md#roles).
- **The language model** answers Quinn's questions: Claude, or a model running locally in Ollama,
  which keeps everything on the machine.  The model sees the questions and the tool results, never
  a token or a tenant id.  See [Ollama or Claude](../README.md#ollama-or-claude).
- **Photon** suggests U.S. addresses as an editor types, and completes the address Quinn is asked
  to change.  No API key.  See [Address completion](../README.md#address-completion).
- **External MCP clients**, such as Claude Code, can use Quinn's tools directly: they register,
  the user signs in and consents, and the tools run with that user's company and role.  See
  [Using TempHire's MCP server from Claude Code](../README.md#using-temphires-mcp-server-from-claude-code).

There are no other systems: TempHire signs users in itself, as its own OAuth 2.1 authorization
server, rather than through an outside identity provider (one can be added; see
[Adding an external provider](../README.md#adding-an-external-provider-such-as-microsoft-entra-id)).

## Level 2: Containers

**For developers and operators**: what runs where, what talks to what, and over which protocol.

```mermaid
%%{init: {"c4": {"c4ShapeMargin": 60, "diagramMarginX": 20}}}%%
C4Container
  title TempHire - containers

  Person(user, "Editor or Reader", "Works for a staffing company, a tenant")

  System_Boundary(temphire, "TempHire") {
    Container(angular, "Angular client", "Angular 22, Optimus UI, Breeze JS", "Single-page app in the browser: search, Resource Management, Quinn's chat pane, usage page")
    Container(react, "React client", "React 19, Mantine, Breeze JS", "The same app, converted to React")
    %% An empty, invisible cell, so that no line runs through a box
    Container(gap, "", "", "")
    ContainerDb(identity, "Identity database", "SQL Server (TempHireIdentity)", "Users, roles, OAuth clients, consents and tokens")
    Container(server, "TempHire server", "ASP.NET Core 10, Breeze .NET 8, EF Core 10, OpenIddict, MCP C# SDK", "Breeze API, sign-in and tokens, validation, Quinn and its MCP server at /mcp")
    ContainerDb(business, "Business database", "SQL Server (TempHire)", "Tenants, staffing resources and their children, lookups, Quinn's usage")
  }

  Boundary(outside, "External systems") {
    System_Ext(model, "Language model", "Claude or Ollama")
    System_Ext(photon, "Photon", "Geocoder")
    System_Ext(mcpClient, "External MCP client", "e.g. Claude Code")
  }

  Rel(user, angular, "Uses", "Browser")
  Rel(user, react, "Uses", "Browser")
  Rel(angular, server, "Queries, saves, Quinn", "JSON/HTTPS, token")
  Rel(react, server, "Queries, saves, Quinn", "JSON/HTTPS, token")
  Rel(mcpClient, server, "Calls tools", "MCP/HTTPS, token")
  Rel(server, identity, "Reads and writes", "EF Core")
  Rel(server, business, "Reads and writes", "EF Core")
  Rel(server, model, "Chat with tool calls", "HTTPS (Ollama: HTTP)")
  Rel(server, photon, "Address search", "HTTPS")

  UpdateRelStyle(user, angular, $offsetX="10", $offsetY="15")
  UpdateRelStyle(user, react, $offsetX="-35", $offsetY="35")
  UpdateRelStyle(angular, server, $offsetX="5", $offsetY="-10")
  UpdateRelStyle(react, server, $offsetX="5")
  UpdateRelStyle(mcpClient, server, $offsetX="-55", $offsetY="25")
  UpdateRelStyle(server, identity, $offsetX="-40", $offsetY="-10")
  UpdateRelStyle(server, business, $offsetX="-40", $offsetY="-10")
  UpdateRelStyle(server, model, $offsetX="35", $offsetY="5")
  UpdateRelStyle(server, photon, $offsetX="5")
  UpdateElementStyle(gap, $bgColor="transparent", $borderColor="transparent", $fontColor="transparent")
  %% One boundary per row: with more, Mermaid splits the screen width between them
  UpdateLayoutConfig($c4ShapeInRow="3", $c4BoundaryInRow="1")
```

- **Two clients, one server.**  The Angular and React clients are the same application, built
  twice; each repository has this server as a git submodule in `server/`.  Each runs its own copy
  of the server with its own pair of databases (port 5000 and `TempHire` for Angular, 5100 and
  `TempHireReact` for React; see [In a client repository](../README.md#in-a-client-repository)), so
  the diagram shows one server container used by either client.
- **Where the clients come from.**  In development each client runs on its own dev server (4200,
  5173) and calls the server across origins (CORS, `AllowedClientOrigins`).  In production its
  build is copied into the server's `wwwroot`, and the server serves it from its own origin.
- **Every request carries an access token.**  The clients sign the user in with the Authorization
  Code flow and PKCE, against the server itself, and send the token with every call.  The
  sign-in page is the server's: no client ever sees a password.
- **Two databases**, as the original desktop application had: the business data, and the users.
  OpenIddict keeps its clients, consents and tokens in the identity database; Quinn's usage table
  lives in the business database, with a context of its own (`QuinnUsageDbContext`).  The server
  migrates and seeds both on startup, a convenience for a sample (see
  [The database schema](../README.md#the-database-schema)).
- **The agent runs in the server, not in the browser**: the model, its API key and the tools stay
  out of the client's reach.  The client sends the conversation and shows the streamed answer.

## Level 3: Components of the server

**For developers working on the server, and for security review**: how a request is
authenticated, authorized, confined to its tenant and validated.  Quinn appears here as one
component, with what it uses; [Quinn's architecture](QUINN-ARCHITECTURE.md) opens it up.

```mermaid
%%{init: {"c4": {"c4ShapeMargin": 60, "diagramMarginX": 20}}}%%
C4Component
  title TempHire server - components

  %% The empty, invisible cells (gap...) leave room, so that no line runs through a box
  Container(gapTopLeft, "", "", "")
  System_Ext(mcpClient, "External MCP client", "e.g. Claude Code")
  Container(spa, "Angular or React client", "Breeze JS", "Single-page app")
  ContainerDb(identity, "Identity database", "SQL Server", "Users, roles, OAuth clients, consents, tokens")
  Container(gapClients, "", "", "")
  System_Ext(photon, "Photon", "Geocoder")

  Container_Boundary(server, "TempHire server") {
    Component(oauth, "Authorization server", "ASP.NET Core Identity, OpenIddict", "Sign-in page, connect/authorize, token, register; TokenClaims puts roles and tenant_id in the token")
    Component(authz, "Token and policy checks", "OpenIddict validation, AudienceCheck, TempHirePolicies", "A valid token for this resource, /api or /mcp; role policies; deny by default")
    Component(address, "Address suggestions", "AddressController, PhotonAddressSuggester", "api/address/suggest, editors only, cached; completes addresses for Quinn too")
    Component(breeze, "Breeze API", "ModelController, LookupsController, ResourceMgtController, ValidationController", "Metadata, lookups, validation rules, queries within BreezeQueryLimits, SaveChanges")
    Component(dbctx, "Tenant-filtered data access", "TempHireDbContext, HttpCurrentTenant", "Global query filter on TenantId; stamps new rows; refuses writes to another tenant's rows")
    Component(quinn, "Quinn", "AgentController, QuinnAgent, MCP server at /mcp", "The AI assistant and its tools")
    Component(validation, "Validation", "IdeaBlade.Validation", "Rules from validation.metadata.json and data annotations")
    Component(save, "Save interceptor", "TempHirePersistenceManager, SaveAggregates, SaveValidationStore, PhoneNumberFormatter", "Editors only, entity types, audit columns, row version; validates the database as it will be after the save; writes phone numbers as (206) 555-1234")
    Component(gapServer, "", "", "")
  }

  Boundary(outside, "Business data and language model") {
    Container(gapBottom, "", "", "")
    System_Ext(model, "Language model", "Claude or Ollama")
    ContainerDb(business, "Business database", "SQL Server", "Tenants, staffing data, Quinn's usage")
  }

  Rel(mcpClient, authz, "MCP calls", "Bearer token")
  %% Rel_Back draws the line from the other end, so that it bends away from the boxes between
  Rel_Back(authz, spa, "API calls", "Bearer token")
  Rel(spa, oauth, "Signs in", "OAuth 2.1, PKCE")
  Rel(mcpClient, oauth, "Registers, signs in", "OAuth 2.1, PKCE")
  Rel(oauth, identity, "Users, clients, tokens")
  Rel(oauth, dbctx, "Finds the company")
  Rel(authz, address, "Editors")
  Rel(authz, breeze, "Authorized")
  Rel(authz, quinn, "Authorized")
  Rel(breeze, dbctx, "Queries")
  Rel(breeze, save, "SaveChanges")
  Rel(breeze, validation, "Serves the rules")
  Rel(quinn, dbctx, "Tool queries")
  Rel(quinn, save, "Changes")
  Rel(quinn, address, "Completes an address")
  Rel(quinn, business, "Usage", "EF Core")
  Rel(quinn, model, "Chat with tool calls", "HTTPS (Ollama: HTTP)")
  Rel(save, validation, "Checks the rules")
  Rel(save, dbctx, "Writes")
  Rel_Back(business, dbctx, "SQL", "EF Core")
  Rel(address, photon, "Search", "HTTPS")

  UpdateRelStyle(mcpClient, authz, $offsetX="7", $offsetY="-60")
  UpdateRelStyle(authz, spa, $offsetX="-15", $offsetY="-20")
  UpdateRelStyle(spa, oauth, $offsetX="50", $offsetY="-110")
  UpdateRelStyle(mcpClient, oauth, $offsetX="25", $offsetY="25")
  UpdateRelStyle(oauth, identity, $offsetX="5", $offsetY="-15")
  UpdateRelStyle(oauth, dbctx, $offsetX="45", $offsetY="30")
  UpdateRelStyle(authz, address, $offsetY="-10")
  UpdateRelStyle(authz, breeze, $offsetX="30")
  UpdateRelStyle(authz, quinn, $offsetX="10", $offsetY="10")
  UpdateRelStyle(breeze, dbctx, $offsetY="5")
  UpdateRelStyle(breeze, save, $offsetX="-10", $offsetY="-5")
  UpdateRelStyle(breeze, validation, $offsetX="5")
  UpdateRelStyle(quinn, dbctx, $offsetX="-20", $offsetY="-10")
  UpdateRelStyle(quinn, save, $offsetX="5", $offsetY="25")
  UpdateRelStyle(quinn, address, $offsetX="5")
  UpdateRelStyle(quinn, business, $offsetX="10")
  UpdateRelStyle(quinn, model, $offsetX="-135", $offsetY="50")
  UpdateRelStyle(save, validation, $offsetX="-45", $offsetY="10")
  UpdateRelStyle(save, dbctx, $offsetX="5")
  UpdateRelStyle(business, dbctx, $offsetX="-25", $offsetY="-25")
  UpdateRelStyle(address, photon, $offsetX="10", $offsetY="-15")
  UpdateElementStyle(gapTopLeft, $bgColor="transparent", $borderColor="transparent", $fontColor="transparent")
  UpdateElementStyle(gapClients, $bgColor="transparent", $borderColor="transparent", $fontColor="transparent")
  UpdateElementStyle(gapServer, $bgColor="transparent", $borderColor="transparent", $fontColor="transparent")
  UpdateElementStyle(gapBottom, $bgColor="transparent", $borderColor="transparent", $fontColor="transparent")
  %% One boundary per row: with more, Mermaid splits the screen width between them
  UpdateLayoutConfig($c4ShapeInRow="3", $c4BoundaryInRow="1")
```

Following one request through it:

1. **Sign-in** (`SignInController`, `AuthorizationController`, OpenIddict over ASP.NET Core
   Identity).  `TokenClaims` writes the user's roles and company (`tenant_id`, a GUID found by
   `TenantResolver` from the email domain, in the business database) into every access token it issues or refreshes, so a
   role change takes effect at the next refresh.  Tokens last 30 minutes and name the resources
   they are for (RFC 8707): the app's tokens name `/api` and `/mcp`, an MCP client's only `/mcp`.
   See [Users and sign-in](../README.md#users-and-sign-in).
2. **Token and policy checks.**  OpenIddict's validation checks the token's signature,
   `AudienceCheck` that it was issued for the resource being called, and the policies in
   `TempHirePolicies` the user's role, endpoint by endpoint.  A fallback policy closes any
   endpoint that doesn't say who may call it.
3. **Breeze queries** run through `TempHireDbContext`, whose **global query filter** adds
   `TenantId = <the token's tenant>` to every query of a tenant-owned entity.  No query names the
   tenant, and the client never sees the column.  `BreezeQueryLimits` caps what a client-composed
   query may ask for (1000 rows, `expand` depth per endpoint).  See
   [Query limits](../README.md#query-limits).
4. **Breeze saves** go through the save interceptor, `TempHirePersistenceManager`: editors only,
   only the staffing entities (lookups are read-only), audit columns, an optimistic concurrency
   check on `RowVersion`, and the validation rules, checked by IdeaBlade Validation against the
   database as it will be after the save (`SaveValidationStore`).  `TempHireDbContext` then stamps
   new rows with the tenant and refuses changes to another tenant's rows (403).  Once the rules
   pass, it writes every phone number it saves as `(206) 555-1234` (`PhoneNumberFormatter`), as
   the clients do when the user leaves the field.  See [Validation](../README.md#validation).
5. **Validation rules are written once**, in `validation.metadata.json` and the entities' data
   annotations.  `ValidationController` serves them to the clients, which check them as the user
   edits; the server checks them again on every save.
6. **Quinn** uses the same data access and the same save interceptor: its tools see only the
   user's tenant, and its changes, an address or a phone number, are saved as Breeze save
   bundles through the interceptor.

### Who may call what

The policies in `TempHirePolicies`, enforced by the server for every endpoint
(`AuthorizationRulesTests` fails for an endpoint that doesn't declare one):

| Who | Endpoints |
|---|---|
| Anyone | Sign-in page, `connect/authorize`, `connect/token`, `connect/logout`, `connect/register` (rate-limited), `.well-known` metadata, the client app's files |
| Any signed-in user | `api/account/me`, `api/model`, `api/lookups`, `api/validation`, Quinn's `api/agent/*` and `api/usage`, connecting to `/mcp` |
| Editor or Reader (`ReadStaffingData`) | `api/resourcemgt` queries; Quinn's read tools |
| Editor (`EditStaffingData`) | `api/resourcemgt/SaveChanges`, `api/address/suggest`, Quinn's address and phone number update tools |

The save interceptor and the MCP server's filters (`McpAccessRules`) check the same
`TempHirePolicies.CanEdit` and `CanRead` again where the work happens.  The clients hide what a
user's role doesn't allow, but that is convenience, not security.

## Keeping the diagrams true

The diagrams are Mermaid, in this file, so they change in the same pull request as the code.
When a part is added or renamed - a controller, a database, an outside service, a tool - update
the diagram it belongs to and the class names in its description.

Mermaid lays a C4 diagram out by itself, so the order of the elements is the layout:

- **Shapes fill rows** of `$c4ShapeInRow`, in the order they are declared: the ones outside any
  boundary first, then each boundary below the one before (`$c4BoundaryInRow="1"`).  Relations are
  drawn as near-straight lines, so a box between two connected boxes gets a line through it.
  Declare connected boxes next to each other, and where a row needs an empty cell, use an
  invisible `gap` element as these diagrams already do (`UpdateElementStyle` with transparent
  colours).
- **A line bends towards the box it starts from.**  Where that takes it through another box,
  `Rel_Back`, with the two boxes swapped, draws the same arrow from the other end.  The first
  relation is the exception: it is drawn straight.
- **Keep one boundary per row.**  Mermaid shares the viewer's screen width between the boundaries
  in a row, so with two the same diagram falls to one column on a laptop, and its lines cross.
  A boundary's first row also goes on counting from the last row of the boundary above, so fill
  that row (with a `gap` if need be) when the next boundary should start with a full row.
- **The margins** (`c4ShapeMargin` 60, `diagramMarginX` 20; 70 for the system context) keep three
  shapes in a row on screens from 1024 pixels wide (1093 for the system context); wider margins
  push that up.
- **`UpdateRelStyle` moves the labels** off the lines, the boxes and each other.  The offsets are
  from where Mermaid puts a label, so check them again after moving a box or changing a label.
- **Check the result** in GitHub's preview, at a normal and a narrow window, before merging.
