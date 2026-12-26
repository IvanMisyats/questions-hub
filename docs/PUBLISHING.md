# Publishing a package

Reference for turning a draft into a public package, from the editor or through the agent API: the rules, the Telegram post, how
the editor page avoids undoing a publication, how it is built and tested, and why it works this way.

- **The endpoint and the MCP tool**, field by field, with the errors: [API.md](API.md#publishing-a-draft). That section is also what an
  agent gets from `get_api_reference`, so the contract lives only there.
- Statuses and access levels, and who sees what: [AUTHENTICATION.md](AUTHENTICATION.md).

## Two ways, one service

`PackagePublisher` is the only code that publishes a package. Both callers get the same checks, warnings, date and post; they differ in
what they may ask for:

| | «Опублікувати» in the editor | Agent: `POST …/publish`, `publish_package` |
|---|---|---|
| Who | An admin, or the editor who owns the package | The same rights, narrowed by the token; `readWrite` scope |
| From which status | Draft and archive | Draft only; an archived package is refused |
| Telegram post | When the package is open to everyone | `notify`, required |
| Publish warnings | A dialog; «Опублікувати все одно» goes on | An error with the list; `ignoreWarnings` goes on |
| Checks the version that was reviewed | No | `expectedVersion`, optional |
| Already published | The page says so and shows the new state | Success, with `changed: false` |

Returning a package to the drafts, archiving it and changing its access level or publication date are done in the editor only.

## Rules

1. **A published package is left alone**, whatever else was asked for: nothing is written and nothing is posted. So repeating a call is safe.
2. **The publication date** is the moment of the publication, but only when it is empty: a package that was public before keeps its
   date, and with it its place on the home page.
3. **The checks run in this order**: rights, status, version, warnings. A package that the caller may not edit is "not found", so its status
   isn't revealed. A refusal writes nothing and posts nothing.
4. **Publish warnings** (`PublishWarnings`, Ukrainian texts) block nothing by themselves; the user decides.
   - ЩДК: a package without questions, or each tour without questions.
   - Своя гра: a package without themes; a theme without a title; a theme that doesn't have 5 questions, unless it is a reserve theme; stages
     that look unintended ([SHVAGER_STAGES.md](SHVAGER_STAGES.md)).
5. **The caches are cleared** after the commit. The package lists are read from the database, but the editors and the tags that the
   filters offer are cached for an hour ([AUTHENTICATION.md](AUTHENTICATION.md), "In code").
6. **At most one Telegram post per publication**, and only after the commit.
7. **The editor doesn't post a restricted package** (registered users or editors only): most of the channel's readers couldn't open the link. The
   level that counts is the one in the database at that moment, not the one an old tab shows; the page says that nothing was posted. Opening the
   package later posts nothing either: for a post, return it to the drafts and publish it again. An agent is asked for `notify` and gets what it chose.

## The Telegram post

`TelegramNotificationService` posts the title with a link, the game type, «(18+)» when the package has that tag, and the editors. It never
throws; the outcome goes back to the caller:

| Outcome | In the API | Meaning |
|---|---|---|
| — | `off` | No post was asked for, or nothing changed. In the editor also: the package is restricted |
| `Sent` | `sent` | Telegram accepted the message |
| `NotConfigured` | `notConfigured` | The server has no bot token; no request was made |
| `Failed` | `failed` | Telegram refused, or didn't answer within 10 seconds. The package is published, and after a timeout the message may still be there |

The 10 seconds are for the whole notification: `HttpClient` would wait 100, longer than a proxy or an MCP client does. The post goes out after the
package's lock is released, so a slow Telegram doesn't hold up other changes, and the client going away doesn't stop it.

Settings: `Telegram:BotToken`, `Telegram:ChannelId`, `Telegram:SiteUrl`. A local run must not post to the real channel:
[LOCAL_DEV.md](LOCAL_DEV.md#telegram-a-local-run-must-not-post).

## How a publication runs

1. Take the package's write lock (`PackageWriteLocks`, up to 10 seconds; then "busy"). Changesets and results loads take the same lock.
2. With `expectedVersion`: take a slot of the full-graph reads, as `GET /packages/{id}` does.
3. In one Repeatable Read transaction: read the row, check, set the status and the date, save, commit. A change that takes no lock (the
   editor's saves, a deletion) fails the save with a serialization error, and the retry sees the new state.
4. Release the lock, clear the caches, post.

Until the checks have passed, the caller going away cancels the call; from then on nothing does, a retry included.

**A lost commit acknowledgement** (the commit landed, the connection broke) still counts as this call's publication, with its one post: nobody else
publishes without the lock, so a retry that finds the package published after its own commit attempt knows who did it. This relies on
`PackagePublisher` being the only place that sets the status. The unit test `PackageStatusWritesTests` lists every assignment of a package's status
in the source code and fails on a new one.

## The editor page

The page (`ManagePackageDetail.razor`, its bar with the status buttons is `PackageEditor/PackagePublication.razor`) keeps the package in memory for as long as the tab is open. Meanwhile an agent, a results load or another tab may
change it, so the page writes only what was done in it:

- **The package card** (title, description, preamble, access level, play dates) saves the fields that differ from what this tab loaded or last saved
  (`PackageCard`). It never writes the status or the publication date. An old tab can't turn a published package back into a draft, nor reopen
  one whose access was restricted.
- **The forms of the tours, blocks and questions** work the same way (`TourForm`, `BlockForm`, `QuestionForm`): each saves the fields, and the list
  of authors, that were edited in this tab (`LoadedForms`). A number is written only when it was edited in the form, and only if the package is a
  ЩДК one with manual numbering in the database at that moment; otherwise the rest is saved and the form says why the number wasn't. No form writes a position, a
  parent tour or block, or a tour's type, so a text saved in an old tab doesn't undo a move or a renumbering.
- **The status buttons and the publication date** write only their own field, and the page changes only after the database did. A failure or a
  refusal leaves the page as it was, with a message next to the buttons.
- **Unsaved edits survive**: after a failed save the next one of the same form writes them too. Those of the package card are also carried over when
  the page reads the package again (after a renumbering, for example); those of the other forms are lost then.
- **One save of a form or reload at a time** (the lock in `EditorSession`): otherwise an earlier save could end last and put older text back.

An old tab goes on showing the old values until it is reloaded, and of two edits of the same field the last one wins. The structural actions
(adding, deleting, moving) are applied to the state the database has: [PROJECT_CONTEXT.md](PROJECT_CONTEXT.md) → "The package editor".

## Where it is

| What | Where |
|---|---|
| The service, its options and outcomes | `Infrastructure/PackagePublisher.cs` |
| Publish warnings | `Utils/PublishWarnings.cs` |
| Telegram | `Infrastructure/Telegram/TelegramNotificationService.cs` |
| Agent layer: request body, scope, write budget, statuses, log line | `Infrastructure/AgentApi/AgentPackagePublisher.cs` |
| REST, MCP | `ManagePackagesController.Publish`, `AgentMcpTools.PublishPackage` |
| The editor's status buttons, warnings dialog, publication date | `Components/PackageEditor/PackagePublication.razor` |
| What a tab of the editor has, and its saves | `Infrastructure/EditorSession.cs` |
| The editor's writes | `Infrastructure/PackageManagementService.cs` (card, status, date, forms, editors, tags, files), `Infrastructure/PackageStructureService.cs` (the structure), `Infrastructure/PackageCard.cs`, `TourForm.cs`, `BlockForm.cs`, `QuestionForm.cs`, `LoadedForms.cs` |

## Tests

| Tests | Cover |
|---|---|
| `PublishWarningsTests`, `TelegramNotificationServiceTests`, `TelegramNotificationServicePostgresTests` | Every warning; the text of the post; every outcome, the timeout |
| `PackagePublisherPostgresTests` | The rules, simultaneous calls, a change or deletion during the call, a lost acknowledgement, the order commit → caches → post |
| `ManagePublishHttpTests`, `AgentMcpTests` | The contract over REST and MCP, the home page and its filters right after a publication |
| `PackageManagementServicePostgresTests`, `PackageCardTests`, `PackageStatusWritesTests` | What each of the editor's writes touches; who may set a status |
| `EditorFormSavesPostgresTests`, `EditorFormsTests` | The forms of the tours, blocks and questions saved from an old tab: what is written, what is kept, ids of another package |
| `EditorPage…PostgresTests` | The page itself: what each action does and says, in two tabs, and with results; the status buttons, the warnings dialog and which packages are posted to the channel (`EditorPagePublicationPostgresTests`), the package card (`EditorPageCardPostgresTests`) |
| `EditorSessionTests`, `EditorSessionPostgresTests` | The state of a tab: reading again after a change, unsaved edits, two saves at a time |
| `AgentApiReferenceTests` | The documented request and response are the real ones |

No test can post to the channel: `QuestionsHubAppFactory` sets an empty token and a dummy channel, and its Telegram client has no network.
Tests that need an answer from Telegram register a `TelegramStub`.

The page tests have no browser. After a change of the status buttons or the forms check there that the focus stays where the user put it while a slow
save runs (hold the package's row in another database session), and what the date inputs show after a refusal.

## Decisions

- **`notify` has no default.** A wrong `true` can't be taken back from the subscribers' phones, and a wrong `false` can't be repeated,
  because the second call changes nothing. The agent has to ask. The REST body is parsed strictly for the same reason: with ordinary binding a
  missing or misspelt `notify` would silently mean `false`, and of a repeated one the last would win.
- **An operation of its own, not a changeset operation.** A changeset is atomic and has a dry run; a post to a channel is neither. A separate tool
  also keeps a routine correction from publishing something on the side.
- **No token scope of its own.** A `readWrite` token can already rewrite the texts of published packages, so publishing a draft gives it no stronger
  reach. Tokens created before the endpoint existed can publish too.
- **No bulk endpoint.** The write budget publishes a hundred packages in under three minutes. Separate calls give each package its own outcome, a
  repeat after a failure is safe, and their order is the order on the home page.
- **A batch gets the dates of its calls**, archive packages too: they come first on the home page then.
- **`ignoreWarnings` instead of a dry run.** It mirrors the editor's dialog, and a package without warnings needs one call, not two. The dialog shows the
  service's list, not what the page believes.
- **Agents can't publish from the archive**: somebody hid that package on purpose.
- **Agents can't unpublish.** Links, favorites and trainings may already point to a public package. That is a decision for its owner.
- **No row in the change history.** A `PackageChangesets` row is a list of operations with a diff; a publication has neither. The record is a log line
  with the token, the user, the package, `notify` and the outcome.
- **A failed post isn't retried.** After a timeout Telegram may have posted the message, and Telegram also limits the messages per minute in a
  channel.

## Known limitations

- The log line is written after the post, to carry its outcome: a server stopped within those seconds leaves a publication without a record. For a
  publication from the editor there is only the line about the Telegram post, without the user.
- After a lost response the repeated call can't tell whether the first one posted (`changed: false`, `notification: "off"`): somebody has to look at the
  channel.
- The editor's message for a busy package names an agent or a results load, although another click can hold the lock too.
- An old tab can still overwrite an agent's edit of the same field, and a list of authors, editors or tags is saved as a whole. Keep the package's
  editor tab closed while an agent works.
- Not there: a choice of the publication date, publishing an open package without a post from the editor (the service takes the option), one summary
  post for a batch.
