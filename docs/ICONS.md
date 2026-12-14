# Icons

This document describes how icons are rendered in the QuestionsHub application.

## Overview

The application uses a centralized SVG sprite file (`wwwroot/icons.svg`) with icons referenced via `<use>` elements. This approach provides:

- **Reduced file size**: Icons are defined once and reused
- **Browser caching**: The sprite file is cached, reducing load times
- **Consistent styling**: Icons inherit text color via `fill: currentColor`
- **No external dependencies**: No icon frameworks or CDNs required

## Available Icons

The following icons are available in the sprite file:

| ID | Name Aliases | Description |
|----|--------------| ------------|
| `i-check` | check, copied | Checkmark for confirmations |
| `i-link` | link | Link/chain icon |
| `i-drag` | drag, handle, grip | Grip dots for drag handles |
| `i-search` | search | Magnifying glass |
| `i-close` | close, x | X/close button |
| `i-group` | group, users, people | Multiple people |
| `i-shield-exclamation` | shield-exclamation, shield | Shield with warning |
| `i-person-plus` | person-plus, user-plus | Person with plus sign |
| `i-person-minus` | person-minus, user-minus | Person with minus sign |
| `i-chevron-left` | chevron-left, arrow-left | Left arrow for pagination |
| `i-chevron-right` | chevron-right, arrow-right | Right arrow for pagination |
| `i-chevron-double-left` | chevron-double-left, chevrons-left | Double left arrow for first page |
| `i-chevron-double-right` | chevron-double-right, chevrons-right | Double right arrow for last page |
| `i-sun` | sun, light | Sun icon for light theme indicator |
| `i-moon` | moon, dark | Moon icon for dark theme indicator |
| `i-download` | download, export | Download / export file |
| `i-eye` | eye, show, visible | Eye icon for show/visible state |
| `i-eye-slash` | eye-slash, hide, hidden | Eye with slash for hide/hidden state |
| `i-person-circle` | person-circle, avatar | Person in circle for user menu |
| `i-home` | home, house | House icon for home navigation |
| `i-folder` | folder, packages | Folder icon for packages navigation |
| `i-person-badge` | person-badge, editor-badge | Person badge for editors navigation |
| `i-person-gear` | person-gear, user-settings | Person with gear for user management |
| `i-plus` | plus, add | Plus sign for add/create actions |
| `i-exclamation-triangle` | exclamation-triangle, warning | Triangle warning icon |
| `i-check-circle` | check-circle, success | Circle with checkmark for success |
| `i-x-circle` | x-circle, error | Circle with X for error/failure |
| `i-envelope-check` | envelope-check, email-confirmed | Envelope with checkmark for email confirmation |
| `i-pencil` | pencil, edit | Pencil for edit actions |
| `i-info-circle` | info-circle, info | Circle with "i" for informational messages |
| `i-question-circle` | question-circle, help | Circle with "?" for help/questions |
| `i-collection` | collection | Stacked cards for empty tour state |
| `i-external-link` | external-link, box-arrow-up-right | Arrow pointing out of box for external links |
| `i-upload` | upload | Upload arrow for import actions |
| `i-arrow-repeat` | arrow-repeat, sync, refresh | Circular arrows for loading/sync |
| `i-box` | box, package | 3D box for packages/items |
| `i-list-ul` | list-ul, list | Bulleted list |
| `i-arrow-left` | arrow-left, back | Left arrow for back navigation |
| `i-exclamation-circle` | exclamation-circle | Circle with "!" for inline errors |
| `i-bar-chart` | bar-chart, stats, statistics | Filled bar chart marking a package that has loaded tournament statistics |
| `i-table` | table, spreadsheet | Table grid: the Google Sheets results platform (Своя гра) |
| `i-heart` | heart | Outline heart: not in favorites (heart buttons, «Обране» nav) |
| `i-heart-fill` | heart-fill | Filled heart: in favorites |
| `i-telegram` | telegram | Telegram logo: footer links to the updates channel and the discussion chat |
| `i-github` | github | GitHub logo: footer link to the source code |
| `i-gmail` | gmail | Gmail logo: footer contact e-mail |
| `i-jar` | jar | Empty jar with lid: footer donation link («Банка на підтримку сайту») |

## Usage

### Using the Icon Component (Recommended)

The preferred way to use icons is through the `Icon.razor` component:

```razor
@* Basic usage *@
<Icon Name="search" />

@* With Bootstrap classes *@
<Icon Name="group" Class="me-2 text-muted" />

@* Custom size (default is 16) *@
<Icon Name="shield-exclamation" Size="64" Class="text-danger" />

@* Accessible icon with title *@
<Icon Name="close" Title="Закрити" />
```

#### Component Parameters

| Parameter | Type | Required | Default | Description |
|-----------|------|----------|---------|-------------|
| `Name` | string | Yes | - | Icon name (case-insensitive) |
| `Class` | string | No | null | Additional CSS classes (e.g., Bootstrap utilities) |
| `Size` | int | No | 16 | Width and height in pixels |
| `Title` | string | No | null | If set, adds accessible title and role="img" |

### Direct SVG Usage

Alternatively, you can use direct SVG markup:

```html
<svg class="icon text-danger me-2" width="16" height="16" aria-hidden="true" focusable="false">
  <use href="/icons.svg#i-trash"></use>
</svg>
```

## Styling

Icons use the `.icon` CSS class defined in `app.css`:

```css
.icon {
    display: inline-block;
    vertical-align: -0.125em;
    fill: currentColor;
}
```

This ensures icons:
- Align properly with text (vertical alignment)
- Inherit color from parent text (`fill: currentColor`)
- Work seamlessly with Bootstrap text utilities like `text-danger`, `text-muted`, etc.

## Adding New Icons

To add a new icon:

1. Open `wwwroot/icons.svg`
2. Add a new `<symbol>` element with a unique ID (prefix with `i-`):
   ```xml
   <symbol id="i-new-icon" viewBox="0 0 16 16">
     <path d="..."/>
   </symbol>
   ```
3. Optionally, add name aliases in `Components/Icon.razor` in the `GetSymbolId` method

**Getting the path data:** download the SVG from jsDelivr with an exact version, e.g.
`https://cdn.jsdelivr.net/npm/bootstrap-icons@1.11.3/icons/<name>.svg`,
`…/npm/simple-icons@13.21.0/icons/<name>.svg` (brand logos, CC0) or
`…/npm/@phosphor-icons/core@2.1.1/assets/regular/<name>.svg`. Then copy the `d` attribute into the
sprite with a script (regex over the file, checking for exactly one `<path>`), not by retyping it:
long path strings break silently. Keep the source's `viewBox`, and check the sprite still parses
(`([xml](Get-Content -Raw wwwroot/icons.svg)).svg.symbol.Count`). In 2026-11 Tabler, Lucide and
MDI had no jar icon; Phosphor's `jar` is the one in use.

## Icon Sources

The icons are based on Bootstrap Icons path data but do not require the Bootstrap Icons package. Only the raw SVG path data is used.

Exceptions, each noted in a comment above its symbol: `i-gmail` is the Simple Icons Gmail mark (CC0, 24×24 viewBox), and `i-jar` is Phosphor Icons' regular `jar` (MIT, 256×256 viewBox). Bootstrap Icons has no Gmail logo and no jar. Brand logos (`i-telegram`, `i-github`, `i-gmail`) are the companies' own marks: don't redraw them. The footer colors Telegram and Gmail with their brand colors (`SiteFooter.razor.css`).
