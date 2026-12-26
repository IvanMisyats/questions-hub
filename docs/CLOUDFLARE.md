# Cloudflare

Site is proxied through **Cloudflare Free** tier for DDoS protection, bot mitigation, and edge caching.

## Critical Blazor Server settings

These must stay as-is or the app will break:

| Setting | Value | Why |
|---------|-------|-----|
| Rocket Loader | **OFF** | Rewrites JS loading, breaks Blazor boot |
| WebSockets | **ON** | Required for SignalR (Blazor Server) |
| Page Rule: `_blazor/*` | **Cache Bypass** (priority 1) | SignalR must never be cached |

E-mail obfuscation is ON: Cloudflare replaces addresses in HTML and adds a script that puts them back when the page loads. HTML that a script
inserts later (`/api/packages/list`, the home page's list) is not decoded, so an address in a package description would read
«[email protected]» after a filter is changed, until a refresh.

## SSL/TLS

- **Encryption mode: Full (Strict)** — both legs encrypted (visitor→Cloudflare, Cloudflare→origin)
- **Origin certificate: Cloudflare Origin CA**, 15-year, at
  `/etc/ssl/cloudflare/questions.com.ua.{pem,key}`. There is **no Certbot on the host** — no ACME,
  no renewal timer, and port 80 is closed at the firewall.
- **Authenticated Origin Pulls: ON.** nginx runs `ssl_verify_client on` against Cloudflare's
  origin-pull CA, so a request that skips Cloudflare — and therefore skips the WAF and the rate
  limits below — is rejected during the TLS handshake.
- Always Use HTTPS: ON
- Minimum TLS: 1.2

> Consequence worth remembering: `curl --resolve questions.com.ua:443:<origin-ip>` cannot work.
> To test the origin directly, point a temporary **proxied** Cloudflare hostname at it (e.g.
> `new.questions.com.ua`) and exercise the real path.

## Page rules

| Priority | Pattern | Action |
|----------|---------|--------|
| 1 | `questions.com.ua/_blazor/*` | Cache Level: Bypass |
| 2 | `questions.com.ua/media/*` | Cache Everything, Edge TTL: 1 month |

## Origin protection

### Authenticated Origin Pulls (primary control)

This is what actually keeps traffic from bypassing Cloudflare. An IP allowlist was considered and
rejected: it needs a refresh treadmill and fails closed on the site if the list goes stale, while
mTLS against a static CA proves the same thing cryptographically and needs no upkeep.

### Nginx — real IP restoration

`/etc/nginx/conf.d/00-shared.conf` (installed from the private ops repo) sets
`real_ip_header CF-Connecting-IP` and includes the generated trusted-range list at
`/etc/nginx/conf.d/includes/cloudflare-real-ip.conf`, so `$remote_addr` and the `X-Forwarded-For`
handed to ASP.NET reflect the real visitor rather than a Cloudflare edge.

### Updating Cloudflare IPs

Automatic: `/usr/local/sbin/cf-ips-refresh` runs monthly, regenerates the include from
<https://www.cloudflare.com/ips-v4> and `ips-v6`, validates with `nginx -t`, and rolls itself back
if the result doesn't parse.

Because access control is enforced by Authenticated Origin Pulls, a stale list degrades only
logging accuracy and per-IP rate limiting — it can never take the site down.

## Nginx rate limiting

`infra/nginx/questions.com.ua.conf` defines two rate limit zones using the real visitor IP (restored from `CF-Connecting-IP`):

| Zone | Rate | Burst | Applied to |
|------|------|-------|------------|
| `qh_api_zone` | 30 req/min per IP | 10 | `/api/v1/` (public API) |
| `qh_auth_zone` | 5 req/min per IP | 3 | `/api/Auth/` (login/register) |
| `qh_manage_zone` | 150 req/min per IP | 50 | `/api/v1/manage/` and `/mcp` (agent API) |

Zone names are namespaced `qh_*` because a second application shares this nginx instance and
`limit_req_zone` lives in the shared http context.

These are first-line defenses before requests reach ASP.NET, which has its own per-API-key rate limiting.

## Browser Integrity Check

Cloudflare answers `403` with **error code 1010** to Python's default `User-Agent` (`Python-urllib/…`) — on every path, including `/api/v1` and `/mcp`. Scripts must send another User-Agent. curl, Node (Claude Code), httpx (Python MCP SDK), reqwest (Codex) and an empty User-Agent pass (checked 2026-10-10).

## Search engines and AI crawlers

The owner's decision: the site is not in search engines or web archives, and its content is not used to train AI. Visitors
come by direct link; the site can't be found by name either.

| Layer | What it does |
|-------|--------------|
| **AI Crawler and Agent access policies** (Security → Settings → Bot traffic) | Training **Block**, Search **Block**, Agent **Allow**. "Search" is not only AI search: it also answers `403` to the real Googlebot and Bingbot |
| **Custom rule** "Block search engines, archivers and SEO crawlers" (Security → Security rules) | `403` on everything except `/robots.txt` for the verified bot categories `Search Engine Crawler`, `AI Search`, `AI Crawler`, `Archiver`, and by User-Agent for Googlebot, bingbot and the crawlers that the policies let through (`meta-webindexer`, MJ12bot, Semrush, Ahrefs, DotBot, …). The names matter: Cloudflare's docs don't say whether the category field is filled in on the Free plan |
| `QuestionsHub.Blazor/wwwroot/robots.txt` | `Disallow: /` and the content signals `search=no, ai-input=no, ai-train=no`, which also reserve the rights under Article 4 of Directive (EU) 2019/790 |
| `X-Robots-Tag: noindex, noarchive, nosnippet` | On every response: from the app (`Program.cs`), and from nginx for `/media/` (`infra/nginx/questions.com.ua.conf`). For search engines that no rule names |
| `/disclaimer`, section 3 | Forbids AI training and text and data mining in the terms of use |

Why it is built this way:

- **Googlebot and Bingbot are allowed in `robots.txt` on purpose.** Google keeps a disallowed URL in its results as a bare link
  and never sees a `noindex` behind a `Disallow`. A `4xx` answer or a `noindex` is what removes a page. For the same reason
  `/robots.txt` itself must stay reachable.
- **Cloudflare's managed `robots.txt` (Bot Preference Sync) must stay off.** It is prepended to ours with `User-agent: *` /
  `Allow: /` and `search=yes`, and when `Allow` and `Disallow` match equally, the less restrictive one wins.
- **The Agent policy stays on Allow**, so that Cloudflare doesn't refuse assistants that act for a person, including clients of
  our own `/mcp`. Assistants that follow `robots.txt` still decline to open the pages themselves.
- **Never block on `cf.client.bot`** (all verified bots): that includes the link previews of Telegram and Facebook.
- **Bot Fight Mode stays off**: custom rules can't exempt a path from it, so it can hit clients of the API and `/mcp`.
- The Free plan has 5 custom rules and no regular expressions in them (`contains` works).

What it can't do: a scraper that poses as a browser gets through (only a package's access level «RegisteredOnly» stops
anonymous readers), and copies that archives and AI datasets already hold stay there.

To check it, request a page with a crawler's User-Agent (expect `403`), with a browser's and with `TelegramBot` (expect `200` and
the `X-Robots-Tag` header), and look at the live `/robots.txt`: no line in it may mention Cloudflare.

Who still crawls the site: the analytics query below with the dimension `userAgent`. A new crawler goes into the custom rule.

## Response times per page

The GraphQL Analytics API (`POST /client/v4/graphql`, dataset `httpRequestsAdaptiveGroups`) shows how long the origin
took per path, without sending the site a single request:

```graphql
{ viewer { zones(filter: {zoneTag: "<zone id>"}) {
  httpRequestsAdaptiveGroups(limit: 50, orderBy: [count_DESC], filter: {
    datetime_geq: "<from>", datetime_leq: "<to>",
    requestSource: "eyeball", clientRequestPath_like: "/editors%"
  }) { count avg { originResponseDurationMs } dimensions { clientRequestPath edgeResponseStatus } }
} } }
```

- **Always filter on `requestSource: "eyeball"`** (visitors). Without it, half of the rows are **504s that are not errors**:
  Cloudflare's own lookups in the Early Hints cache (`earlyHintsCache`), logged as 504 when nothing is cached.
- `499` means the visitor gave up waiting, `524` that the origin took longer than Cloudflare waits. Many 499s on one path
  are the first sign of a slow page.
- A duration of `-1` means that no answer came from the origin.

## Email (receiving and sending)

Set up 2026-11-14 through the Cloudflare API MCP server (`https://mcp.cloudflare.com/mcp`, user scope, OAuth login).

- **Receiving: Cloudflare Email Routing.** One rule forwards `admin@questions.com.ua` (the site's public contact address, `SiteLinks.ContactEmail`) to the admin's private inbox. That inbox is a verified destination address in Cloudflare only, never in the code or the env files. There is no catch-all, so Cloudflare rejects mail to any other address. Enabling Email Routing added three MX records (`route1/2/3.mx.cloudflare.net`) and the routing DKIM key `cf2024-1._domainkey`, all locked by Email Routing.
- **Sending: Mailjet** (`noreply@questions.com.ua`; DKIM `mailjet._domainkey`).
- **SPF: exactly one record**, holding both: `v=spf1 include:spf.mailjet.com include:_spf.mx.cloudflare.net ~all`. A second `v=spf1` record makes every SPF check fail (permerror). Cloudflare adds its own SPF record only when none exists, so a new mail service has to be merged into this one by hand. The old `+a +mx +ip4:<old box>` entries were dropped then, because the app sends only through Mailjet's API.
- **DMARC** `p=none; adkim=s; aspf=s` (strict alignment): mail that claims `@questions.com.ua` must be DKIM-signed for this domain. A Gmail "Send mail as admin@" alias therefore has to use Mailjet's SMTP (`in-v3.mailjet.com:587`, Mailjet API key/secret), not `smtp.gmail.com`.
- Through the API, enable routing on the root domain with `POST /zones/{zone_id}/email/routing/enable`. `POST …/email/routing/dns` with a `name` only accepts subdomains (error 2007).

## Do NOT enable

| Setting | Why |
|---------|-----|
| Rocket Loader | Breaks Blazor JS bootstrap |
| SSL Flexible mode | Creates redirect loops; the origin has a valid Origin CA cert |
| Turning off Authenticated Origin Pulls | nginx would still demand a client cert and every request would fail |
| Proxy on `mail` / non-HTTP records | Cloudflare only proxies HTTP/HTTPS |
