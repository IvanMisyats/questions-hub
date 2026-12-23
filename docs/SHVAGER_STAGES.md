# Stages (етапи) in Своя гра packages

Reference for dividing a Своя гра package into stages: what they are for, what users see, how they behave when themes
move, and how they are stored and exchanged.

## What it does

A Своя гра tournament is often played in rounds: about 8 themes each, every round on its own days and with its own results
tabs. As one package it would be a flat list of 30–50 themes; as a package per round, a reader of one round doesn't see the
others. So a package can be divided into named **stages** («Етап 1», «Фінал»), the way a ЩДК package is divided into tours.

The division is optional: a package without stages has no trace of them.

**When rounds go into one package:** one tournament played without a break, by the same author or editors. The rounds of a
league season stay separate packages.

A stage has a name and nothing else: no dates, editors, preamble or favorites of its own.

## What users see

- **Package page:** the stage name is a heading above its first theme. The sidebar shows it above the stage's themes. On
  screens without the sidebar (below 992 px) links to all stages follow every stage heading, so a reader anywhere in a long
  package is at most one stage away from them; a package with a single stage has no such links.
- **Link to a stage:** the link to its first theme (`/package/{id}#tour-{tourId}`), since the heading is inside that theme's
  section. The button next to the stage name copies it, as the one next to a theme does.
- **Results page:** a row with the stage name in the board and in the per-theme table.
- **Training:** the stage name before the theme on the card, and above the stage's themes in the question list.
- **Theme numbers** run through the whole package (1…N), as ЩДК questions do by default.

When the first theme of a stage isn't shown (no statistics, no playable questions), the name goes to the stage's first shown
theme. A stage with no shown theme isn't named.

## In the editor

Every theme has the input **«Тут починається етап»**: the name of the stage that starts at this theme, empty when none does.
The stage lasts until the next theme with a name, or the end of the package. The list shows the name above the theme.

- To rename a stage, change the name; to remove the division, clear it.
- The name can be set and changed with results attached: it doesn't change which question is which.
- Warnings are shown above the list and before publishing, and block nothing: themes before the first stage belong to none;
  two stages have the same name (allowed, usually a typo).

**The name stays in its place when themes move:**

| What happens to the theme | What happens to the stage |
|---|---|
| The first theme of a stage is moved away or deleted | It starts at the next theme of the stage |
| The only theme of a stage is moved | The name moves with it |
| The only theme of a stage is deleted | The stage disappears |
| A theme is dropped right before the first theme of a stage | It joins the previous stage. To open the stage with it, type the name on it and clear the old one |
| A theme without a name is moved or added before the first theme of the package | The stage that starts the package starts at it |

## Storage and exchange

- **Database:** `Tour.Stage`, `varchar(100)`, null. The value is trimmed, with single spaces; empty = null.
- **`.qhub`:** optional `stage` on a tour, format version `1.3` ([PACKAGE_FORMAT.md](PACKAGE_FORMAT.md)). Older files stay
  readable; an older reader warns about the version and ignores the field. In a ЩДК package the field is ignored with a
  warning; a name over 100 characters is cut with a warning. A DOCX import doesn't recognize stages.
- **Public API and the agent's package tree:** `stage` (string or null) on a tour; part of the content version
  ([API.md](API.md)).
- **Changesets:** `set.stage` in `updateTour` and `addTour`; refused for a ЩДК tour and over 100 characters. When a moved or
  deleted theme hands the name over, the change of the other theme is recorded in the same operation, so it is in the diff
  and in the history.

## Implementation

**`Utils/ShvagerStages.cs`** holds pure functions and is the only place that interprets `Tour.Stage`:

- `WithHeadings` → the shown themes, each with the stage name to print before it, or null;
- `StageOf` → the name of the stage a theme is in;
- `Heir` → the theme that takes the name over when another one leaves its place; `AfterMove` → the stage values that one move
  changes. Both compare themes by reference: pass lists of the same instances;
- `Warnings` → the texts for the editor.

The editor (`PackageManagementService`) and changesets (`ChangesetEngine`) share `Heir` and `AfterMove`, so they can't disagree.

**Editor service:**

- `MoveTour(package, tour, after which one)` applies one move to the order the database has now, not the page's whole list: a
  tab opened before someone else's change doesn't undo it. The tour ids come from the browser, so both must be in the page's
  package.
- `SetTourStage` writes only this field, and saving another field of the theme never writes the stage.

**A new projection of `Tour`** (`new Tour { … }`, a DTO, a record) that shows or keeps stages has to copy `Stage`: a forgotten
one silently loses the headings.

## Decisions

- **A divider on the theme a stage starts at.** A stage is identified by its first theme, never by its name. Alternatives:
  - *Stage = tour, theme = block*, the ЩДК structure: a theme is a `Tour` in about 50 files, in links, favorites, statistics
    and every existing package, and readers would see almost the same page.
  - *A `Stage` table*: it needs its own operations, ordering and contiguity rules, and nothing but the name is wanted.
  - *The name on every theme of the stage*: a rename is many writes, and a moved theme splits the stage.
- **The word is «Етап», not «Тур»:** in the code, the file format and the API of Своя гра a "tour" is already a theme. The
  name itself is free text: «Коло 1» and «Фінал» are fine.
- **No draggable dividers between the themes.** They would tell "the last theme of stage 1" from "the first theme of stage 2"
  after a drop, but need a second kind of list item and a second set of rules.

## Not supported

Dividing a DOCX import into stages; training or results of one stage; merging packages in the UI (export them, join the
themes in one `.qhub` and import it).
