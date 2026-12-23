# Publishing through the agent API: specification

Status: not implemented. Ready to hand over.

An agent can import a package, correct it and attach its results, but publishing it is a click in the editor, and every
click posts to the Telegram channel. For a batch of archive packages that means one click and one post per package.

**Goal:** publish a draft through REST and MCP, with an explicit choice whether the channel is notified. The rules are the
editor's, in one implementation that both use.

Read first: [API.md](API.md) ("Agent API"), [AGENT_API_PLAN.md](AGENT_API_PLAN.md) (decision log),
`Infrastructure/AgentApi/AgentPackageDeleter.cs` (the closest existing operation: the order of the checks, the lock, the
transaction, the error mapping).

## Scope

| In | Out |
|---|---|
| `POST /api/v1/manage/packages/{id}/publish`, MCP `publish_package` | Unpublish, archive, access level: the owner does it in the editor |
| One shared publishing service, used by the editor's «Опублікувати» too | Choosing a publication date |
| Two fixes in the editor that the feature depends on (below) | A "without notification" choice in the editor (easy to add later: the service takes the flag) |
| | Publishing many packages in one call; a summary post for a batch |

## Contract

```http
POST /api/v1/manage/packages/512/publish
Authorization: Bearer qh_pat_…
Content-Type: application/json

{ "notify": false, "expectedVersion": "a3f9…", "ignoreWarnings": false }
```

| Field | Required | Meaning |
|---|---|---|
| `notify` | **yes** | `true` posts to the Telegram channel, exactly as the editor's button does; `false` publishes silently |
| `expectedVersion` | no | The package `version` that was reviewed; a different current version → `409`. An empty string never matches |
| `ignoreWarnings` | no, `false` | Publish although the package has publish warnings |

`readWrite` scope. MCP: `publish_package(packageId, notify, expectedVersion?, ignoreWarnings = false)`.

Response **200**:

```json
{
  "id": 512,
  "title": "Клубна ліга 2003-2004. Етап 3",
  "status": "published",
  "publicationDate": "2026-01-17T18:05:12Z",
  "changed": true,
  "notification": "off",
  "warnings": []
}
```

- `changed` is `false` when the package was already published. Nothing is written and nothing is posted then, whatever `notify`
  says, so repeating the call after a lost response is safe.
- `notification`:

| Value | Meaning |
|---|---|
| `off` | `notify` was false, or nothing changed |
| `sent` | Telegram accepted the message |
| `notConfigured` | the server has no bot token |
| `failed` | Telegram refused or didn't answer in time. The package **is** published |

- `warnings`: the warnings that `ignoreWarnings` overrode.

Errors are `{ "error": "…" }`, in this order of checks:

| Status | When |
|---|---|
| `401`, `403` | invalid token; read-only token |
| `400` | no `notify`, a wrong type, an unknown property |
| `429` | write budget (`Retry-After`) |
| `503` | another change is being applied to the package, or the graph reads are busy (`Retry-After: 5`) |
| `404` | a package outside the token's rights, or missing. Checked before the status, so the status isn't revealed |
| `409` | the package is archived; or a stale `expectedVersion` |
| `422` | publish warnings without `ignoreWarnings`: `{ "error": "…", "warnings": ["Тема 3 не має назви"] }`. Nothing is published |

An already published package answers `200` before `expectedVersion` and the warnings are checked: there is nothing left to protect,
and a retry must succeed.

## Behaviour

1. **Drafts only.** A published package is a no-op; an archived one is refused, because somebody hid it on purpose. Only the editor may
   publish an archived package, as today: a separate option of the service (`AllowArchived`), which the agent layer never sets.
2. **`PublicationDate`** is set to now only when it is empty, as in the editor: a package that was published before and returned to
   drafts keeps its date.
3. **Warnings** are today's `GetShvagerPublishWarnings` (Своя гра: a theme without a title, a theme with ≠5 questions that isn't a
   reserve theme, `ShvagerStages.Warnings`). ЩДК packages have none. The text stays in Ukrainian. The MCP tool reports them as an
   error that lists the warnings and tells the agent to show them to the user before it repeats the call with `ignoreWarnings`.
4. **Caches.** After the commit: `PackageListService.InvalidateCache()` and `TagService.InvalidatePopularTagsCache()`. Without them the
   package is missing from the lists for up to an hour.
5. **The notification goes after the commit and outside the package lock.** It must not hold up other changes, and its failure must
   not undo the publication. Give it its own timeout of 10 seconds: `HttpClient` waits 100 by default, longer than a proxy or an MCP
   client would. The client going away doesn't cancel it.
6. **At most one post per publication.** Two simultaneous calls, or a call and a click in the editor: exactly one gets
   `changed: true`, and only that one posts. If a commit's acknowledgement is lost and it can't be told who published, no post is better
   than two.
7. **Log line** with the token id, user id, package id, title, `notify` and the outcome. It is the only record of who published.

## Implementation

### `PackagePublisher` (new, `Infrastructure/`)

The one implementation of steps 1–6, without anything about tokens. Suggested shape:

```csharp
record PublishOptions(bool Notify, string? ExpectedVersion = null, bool IgnoreWarnings = false, bool AllowArchived = false);

Task<PublishResult> Publish(int packageId, PublishOptions options, Func<Package, bool> canEdit, CancellationToken ct);
```

- Takes the package's `PackageWriteLocks` lock (10 s; a refusal, not an exception from the depths), releases it before the notification.
- Loads the package, checks and saves in one Repeatable Read transaction under `CreateExecutionStrategy()`; the whole delegate is
  repeatable (`ChangeTracker.Clear()`). A package deleted meanwhile is "not found".
- `expectedVersion` needs the full graph: `AgentPackageReader.EnterGraphRead` and `PackageGraph.Fingerprint`, as in
  `AgentPackageDeleter`. Skip that load when it isn't given; the warnings need only tours and question numbers.
- The warnings become a pure static method on a package graph, so the editor's dialog and the service can't disagree.

### `TelegramNotificationService`

`NotifyPackagePublished` returns the outcome (`Sent`, `NotConfigured`, `Failed`) instead of `Task`. It still never throws.
`SendMessage` has to report a non-success status; today it only logs it. The message text doesn't change.

### Agent layer

`AgentPackagePublisher`, shared by REST and MCP like `AgentPackageDeleter`: scope, the write budget
(`RateLimitBudgets.AgentWrite`), `CanEditAsAgent` on the current row, the mapping of refusals to statuses.

**The request body must not guess.** With a plain `bool Notify` a missing or misspelt property binds to `false`. Use `bool?` with an
explicit `400`, and refuse unknown properties (`JsonUnmappedMemberHandling.Disallow` on the body record); `ApiErrorResponses`
already turns binding errors into the documented shape. In MCP the parameter has no default, so it is required in the tool's schema.

MCP annotations: `Destructive = true` (visitors and subscribers see the effect), `Idempotent = true`, `ReadOnly = false`,
`UseStructuredContent = true`. The description says: publish only when the user asked for it; ask whether to notify the channel; for
several packages use `notify: false`, because each `true` is a separate post.

### Editor (`ManagePackageDetail.razor`)

- `ApplyStatusChange(Published)` calls `PackagePublisher` with `Notify` and `AllowArchived` set, and takes the status and date from the
  result. Publishing from the archive posts to the channel too, as today. The warnings dialog stays: its confirmation is
  `IgnoreWarnings`.
- «У чернетки» and «Архівувати» stay as they are.
- The refusals get messages in Ukrainian. When the package was already published (in another tab or by an agent), the page just shows the
  new state.

**Two existing bugs to fix with it:**

1. **An ordinary save reverts a publication.** `SavePackageAsync` runs whenever a field of the package card loses focus, edited or not,
   and writes `dbPackage.Status = _package.Status`. An editor tab opened before the API call thus silently turns the package back into
   a draft. Remove that line: only `ChangeStatus` changes the status. `SavePackageWithPublicationDateAsync` has the same problem when only the date is
   edited: it should write only the date then.
2. **The channel is notified even when publishing failed.** `SavePackageWithPublicationDateAsync` swallows the exception and shows
   «Помилка збереження», then `ApplyStatusChange` posts to Telegram anyway. With the shared service the post follows a successful
   commit only, and a failure leaves the page's status as it was.

## Decisions

- **`notify` has no default.** A wrong `true` can't be taken back from the subscribers' phones, and a wrong `false` can't be
  repeated, because the second call changes nothing. The agent has to ask.
- **An operation of its own, not a changeset operation.** A changeset is atomic and has a dry run; a post to a channel is neither.
  A separate tool also keeps a routine correction from publishing something on the side.
- **No new token scope.** A `readWrite` token can already rewrite the texts of published packages, so publishing a draft gives it no
  stronger reach. **Existing `readWrite` tokens get the ability with the deploy**; the owner has to agree to this.
- **No bulk endpoint.** The write budget of 40 calls a minute publishes a hundred packages in under three minutes. Separate
  calls give each package its own outcome, a repeat after a failure is safe, and their order is the order by publication date on the
  home page.
- **`ignoreWarnings` instead of a dry run.** It mirrors the editor's dialog, and a package without warnings needs one call, not two.
- **No unpublishing.** Links, favorites and trainings may already point to a public package. That is a decision for its owner.
- **No row in the change history.** A `PackageChangesets` row is a list of operations with a diff; a publication has neither.
- **A failed notification isn't retried.** After a timeout Telegram may have posted the message, and Telegram also limits the messages
  per minute in a channel.

## Tests

Never post to the real channel. The channel id in `appsettings.json` is the real one, and only the empty bot token keeps the
tests silent: replace the HTTP handler in every test that sets a token.

**Unit** (`QuestionsHub.UnitTests`): the warnings method (each rule, a reserve theme, ЩДК → none); `TelegramNotificationService` outcomes
(ok, a 4xx/5xx, a timeout, no token).

**HTTP** (new `ManagePublishHttpTests`, modelled on `ManagePackageDeleteHttpTests`):

- `notify: false` publishes, sets the date and sends no request to Telegram; `notify: true` sends exactly one;
- a repeated call → `changed: false`, the same date, no message, also with an outdated `expectedVersion`;
- an existing publication date is kept;
- no `notify`, `"notify": "false"`, `"notfy": false` next to a valid body → `400`, still a draft;
- read-only → `403`; another user's package or one outside the token's list → `404`, whatever its status; archived → `409`;
- a stale or empty `expectedVersion` → `409`, still a draft; the current one publishes;
- Своя гра with warnings → `422` with the list, still a draft; with `ignoreWarnings` → published, the list in the response;
- Telegram answers 500 or hangs → `200`, `notification: "failed"`, the package is published, the call ends within the timeout;
- refused calls count against the write budget, then `429`; the lock held by another change → `503`;
- the client goes away after the commit: the notification is still sent.

**PostgreSQL:** two simultaneous calls → one `changed: true`, one message; publishing against a concurrent deletion of the draft →
one of them wins, without a 500.

**Lists:** the package appears on the home page and in the public API right after the call, with the list caches warmed before it.

**MCP** (`AgentMcpTests`): the tool is listed, `notify` is required in its schema, the warnings come back as a tool error.

**Editor:** publishing still posts once, from a draft and from the archive; a tab opened while the package was a draft saves a new title after the API published
it → the package stays published; a failed save posts nothing.

## Documentation

- `API.md`: the endpoint in the table, a section "Publishing a draft" (it is also what `get_api_reference` returns), the shared
  write budget row, the MCP table.
- The MCP server instructions (`AgentApiReference.cs`): publish only at the user's request, and ask about `notify`.
- `AgentTokens.razor`: the warning for an admin's unrestricted token says «…змінювати, а чернетку — видалити»; add publishing.
- `AGENT_API_PLAN.md` (decision 7) and `AGENT_EDITING_PLAN.md` (decision 6) list publishing as out of scope: point to the new
  section.
- `SITE_SPECIFICATION.md`: "Package Status" and "Notifications".
- `.claude/skills/qh-upload/SKILL.md`, "Finish": the package stays a draft **unless the user asks to publish it**.
- `CLAUDE.md` and `BACKLOG.md`: remove the rows of this plan. Move "Decisions" to the new section or to `AGENT_API_PLAN.md`, then delete
  this file.

## Done when

- The tests above and the full suite pass.
- On a local run with a temporary token: import a draft, publish it over MCP with `notify: false`, see it on the home page at once.
  The log shows the publication and no Telegram request.
- No migration, no new settings, no change to the text of the Telegram message.
