# agent-kit

Shared building blocks for products that agents connect to: an MCP authorization server, owner sign-in, PostgreSQL
helpers, storage signing, and the tooling around them. MIT licensed. The packages publish to nuget.org and npm.

Each package is extracted from code that already runs in production, stripped of that product's specifics behind
small interfaces the host implements.

## Packages

| Package | What | Status |
| --- | --- | --- |
| NuGet [`AgentKit.McpOAuth`](src/AgentKit.McpOAuth/README.md) | MCP authorization server on OpenIddict. PKCE S256, hashed reference tokens, audience pinning, RFC 9728 discovery, a POST-only consent gate, uncached per-call revocation, issuer pinning behind a proxy | **built** |
| NuGet [`AgentKit.ProviderSignIn`](src/AgentKit.ProviderSignIn/README.md) | Server-driven Google and Discord sign-in. PKCE S256, a single-use state bound to the browser, an ID token check with nonce, a verified (provider, account id) for the host to bind, never matched by email | **built** |
| NuGet [`AgentKit.Secrets`](src/AgentKit.Secrets/README.md) | Secrets at rest: a keyring of master keys from configuration (current seals, previous only open), key ids that open nothing, AES-256-GCM with associated data naming the row | **built** |
| NuGet [`AgentKit.Push`](src/AgentKit.Push/README.md) | Web Push on the BCL: RFC 8291 encryption, the RFC 8292 VAPID header, key and subscription checks, and the receiving side for tests | **built** |
| NuGet [`AgentKit.Fetch`](src/AgentKit.Fetch/README.md) | Outgoing HTTP to addresses someone else chose: one table of public addresses, checked at connect time so redirects and DNS rebinding meet it | **built** |
| NuGet [`AgentKit.Social`](src/AgentKit.Social/README.md) | Post to Bluesky, Mastodon, Discord and X behind one contract: per-network composing limits, pictures as native media (a link card without them), a result with the post's URL or a reason, and an idempotency ledger the host backs so a retry never posts twice where the network can be asked. Built on Channels' Discord webhook reading and its reading of an answer | **built** |
| NuGet [`AgentKit.Channels`](src/AgentKit.Channels/README.md) | Messages to Discord and Slack webhooks, ntfy and signed outgoing webhooks: agent text escaped per destination, one reading of the answer, one retry schedule. The lower layer Social's Discord channel posts with | **built** |
| NuGet [`AgentKit.Mail`](src/AgentKit.Mail/README.md) | Email through Resend's REST API without its SDK: one send contract with an idempotency key, a result that is sent with Resend's id or a reason, the RFC 8058 one-click unsubscribe headers, and Resend's delivery webhooks verified (Svix, the Standard Webhooks scheme, on Channels' verifier) and read | **built** |
| NuGet [`AgentKit.Export`](src/AgentKit.Export/README.md) | "Export everything" for a Postgres service: an allowlist per table checked against the live schema (nothing added later leaks or goes missing by default), one JSON document streamed from one snapshot, and reading it back through Postgres's own JSON conversion | **built** |
| NuGet [`AgentKit.Fal`](src/AgentKit.Fal/README.md) | fal.ai's queue API (submit, status, result, cancel) as outcomes: a submit whose fate is unknown is never paid twice, the key only reaches fal or a loopback mock, and only fal's error type is kept, never its text | **built** |
| NuGet [`AgentKit.Postgres`](src/AgentKit.Postgres/README.md) | Append-only guard, worker-cursor leases, a run-once migrator: UPDATE, DELETE and TRUNCATE refused with clear-only foreign keys, one lease holder at a time on database time with a "new since" window held behind open transactions, each script once under an advisory lock with bounded, retried lock waits | **built** |
| NuGet [`AgentKit.Storage`](src/AgentKit.Storage/README.md) | S3 SigV4 query presigner that signs Content-Length: presigned PUT bound to a size and a type, GET with signed response overrides, path-style or virtual-hosted, an exact window from a TimeProvider | **built** |
| npm `@agentkit/tooling` | Railway CLI wrapper, a ship-gate core, bundle budgets, a theme contrast check | planned |
| npm `@agentkit/tokens` | Design tokens, focus rings, reduced motion | planned |

## AgentKit.McpOAuth in short

```csharp
builder.Services.AddMcpOAuth(o =>
{
    o.PublicUrl = "https://mcp.example.com";      // issuer; <it>/mcp is every token's audience
    o.ConnectionString = connectionString;        // PostgreSQL, schema from McpOAuthSchema.ReadScript()
    o.Scope = "tasks";
    o.Clients.Add(McpOAuthClient.ClaudeAi);
    o.MetadataDocumentHosts.Add("chatgpt.com");
});
builder.Services.AddScoped<IMcpConnectionStore, MyConnections>();   // create, resolve (uncached), your choices
builder.Services.AddSingleton<IMcpConsentOwner, MyOwnerCheck>();    // who may consent

app.UseMcpOAuth();
app.UseAuthentication();
app.UseMcpOAuthGate();
app.UseAuthorization();
app.MapMcpOAuth();
```

The [package README](src/AgentKit.McpOAuth/README.md) covers the full contract: what the host implements, the schema,
revocation and operational notes.

## AgentKit.ProviderSignIn in short

```csharp
builder.Services.AddProviderSignIn(o =>
{
    o.PublicUrl = "https://app.example.com";      // redirect URIs: <it>/api/auth/{google,discord}/callback
    o.Google.ClientId = …; o.Google.ClientSecret = …;     // each provider optional
    o.Discord.ClientId = …; o.Discord.ClientSecret = …;
    o.ConnectionString = connectionString;        // optional; schema from ProviderSignInSchema.ReadScript()
});
builder.Services.AddScoped<IProviderSignInCompletion, MySignIn>();  // (provider, account id) → your user, your session

app.MapProviderSignIn();                          // /api/auth/providers, /{provider}/start, /{provider}/callback
```

The [package README](src/AgentKit.ProviderSignIn/README.md) covers purposes (setup, bind), the state store and the
provider consoles.

## Develop

- **Requirements.** The .NET 10 SDK and a local PostgreSQL.
- **Tests.** The tests create a throwaway database per run through an admin connection:
  `AGENTKIT_TEST_ADMIN_CONNECTION`, default `Host=localhost;Username=postgres;Database=postgres` (password from pgpass).

```bash
dotnet build AgentKit.slnx
```

```bash
dotnet test --project tests/AgentKit.McpOAuth.Tests
```

```bash
dotnet test --project tests/AgentKit.ProviderSignIn.Tests
```

Secrets, Push, Fetch, Social, Channels, Fal and Storage need no database: `dotnet test --project tests/AgentKit.Secrets.Tests` (and
`.Push.`, `.Fetch.`, `.Social.`, `.Channels.`, `.Fal.`, `.Storage.`). Social's tests fake the four networks behind the package's HttpClients; nothing
leaves the process.

The tests are blackbox: a minimal host uses the package exactly as a product would, and every assertion goes through
HTTP. ProviderSignIn's tests talk to stub Google and Discord servers behind the package's HttpClient; the stubs check
the client secret, the redirect URI and the PKCE verifier as the real ones do.

## Versions and publishing

- **Versions.** Nobody bumps versions by hand. CI builds `0.1.<run number>`, and a local build is `0.1.0-dev`.
- **CI.** Every push and pull request builds, tests against PostgreSQL 18 and packs.
- **Publishing.** A push to `develop` publishes to nuget.org through Trusted Publishing: no API key is stored; nuget.org
  trusts this repository's `ci.yml` through GitHub's OIDC token. It runs when the repository variable `NUGET_USER`
  (the nuget.org profile name) is set; otherwise the publish job is skipped and the packages stay attached to the run.
- **Changes.** [CHANGELOG.md](CHANGELOG.md) lists them per package.
