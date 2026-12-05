# UI overhaul plan

Status: **planning** (December 2026). Nothing in this document is built yet, apart from the two precedents
named under "Where we start from".

## Goal

Replace the game's 2002-era interface, screen by screen, with a modern layout that is easier to navigate and
visually clean, while keeping what makes the game feel like itself.

What "keeping the essence" means here:

- **Dense and contextual, not simplified.** The game has deep features and several things usually need to be
  visible at once (your needs *and* who is on the lot, the catalogue *and* the lot). The new interface
  organises that density; it does not hide it behind big touch targets. Simitone's tablet-style interface is
  the look to avoid.
- **The game's own cues stay.** Yellow for money and names in chat, green/amber/red need bars, the plumbob
  green for mood, and a faint glossy top edge on panels as a nod to the original plastic.
- **Chat keeps the original dialogue font.** Everything else uses Rubik (see pull request 22).
- **Brand colours.** Dark navy panels (`#0A1626` to `#16314F`) with the teal accent (`#3FD9D0`), from
  the `branding` repository.

## Design reference

`mockups/index.html` holds the first three screens at the game's 1024×768 window size, drawn over a real lot
screenshot:

1. **Live mode**: the round control panel becomes anchored groups. Sim card, mode tabs, the eight needs and
   the Sims on the lot (shown together, side by side) along the bottom; camera controls bottom right; chat
   on the left; inbox, bookmarks, friends, map and settings top right; action queue under the clock.
2. **Buy mode**: a catalogue drawer with categories, search and sort, and a detail pane for the selected
   object.
3. **Sim panel**: skills, skill locks, friends and career as one tabbed side sheet.

To view it, serve the repository root and open the page (it loads Rubik from Google Fonts and the chat font
from the content sources):

```bash
python3 -m http.server 8737
```

Then open `http://localhost:8737/Documentation/ui-overhaul/mockups/`.

Caveats: portraits and object thumbnails are placeholders, the names and numbers are invented, and the
groupings were designed from general knowledge of the game rather than from a walk through every existing
panel. Phase 0 corrects that.

## Where we start from

Measured on `main` in December 2026:

| Area | Files | Lines | Notes |
| --- | --- | --- | --- |
| `tso.client/UI/Panels` (top level) | 60 | 20,400 | Control panel, live/buy/build/house modes, person and lot pages, options, inbox, chat |
| `tso.client/UI/Panels/EODs` | 39 | 21,000 | Object plug-in interfaces (job objects, games, pizza, slots and so on) |
| `tso.client/UI/Panels/Neighborhoods` | 22 | 4,900 | Neighbourhood pages, ratings, elections |
| `tso.client/UI/Panels/LotControls` | 14 | 2,100 | In-lot tools |
| `tso.client/UI/Screens` | 18 | 6,500 | Login, Sim selection, Create-a-Sim, loading, lot and city screens |
| `FSO.UI` (framework and controls) | 85 | 18,000 | `UIElement`, `UIContainer`, `UICachedContainer`, tweens, text, MSDF fonts, 23 controls |

How the current framework works:

- Every element is placed at a fixed pixel position. There is no layout system beyond `IUIAutoSize`.
- 54 files build their layout from the original game's UI scripts (`RenderScript`) and sprite skins.
- Scaling is a single global `DPIScaleFactor`, referenced in about 108 places.
- Text is drawn from MSDF font atlases and stays sharp at any scale.

Two precedents already in the code:

- **`CASScreenV2`** (the modern Create-a-Sim, behind `GlobalSettings.ModernCAS`): a new view that subclasses
  the old screen, hides the sprite interface and reuses the old data controls, so the save path and server
  messages are untouched. This is the conversion pattern for everything else.
- **Rubik as the UI font** with the original font as fallback and chat font (pull request 22).

## Approach

**Extend the in-house framework; do not replace it.** Old and new panels have to live side by side for a
long time. A third-party framework (Gum, Myra) would have to share input handling, focus, text rendering and
render-target caching with the existing element tree, and that integration is where most of the risk would
sit. This is a judgement call, not a measured result: neither library has been prototyped here. If the
foundation phase goes badly, revisit it then.

**Convert behind a flag, one surface at a time.** Each new surface ships behind a setting, defaults to off
until it is at parity, and leaves the classic one available. Every step is releasable.

**Views change; behaviour does not.** New panels reuse the existing controllers, data bindings and server
messages. A conversion that needs a protocol or simulation change is out of scope for this project and gets
its own discussion.

### What the foundation adds to `FSO.UI`

1. **Layout**: stack, grid and anchor containers with padding and gap, measured and arranged in two passes,
   re-run on window resize. Fixed positions keep working for old panels.
2. **Theme**: one place for colours, radii, spacing and type sizes, so a panel never hard-codes them.
3. **Vector-drawn surfaces**: rounded panels, pills, bars and focus rings drawn with a small
   signed-distance shader, so they need no sprite skins and stay sharp at any scale. This needs both a
   DirectX and an OpenGL build of the shader.
4. **Controls** on top of those: panel, button, icon button, tab strip, progress bar, text field, list and
   grid with virtualised scrolling, tooltip, side sheet and drawer, toast.
5. **Icons**: one vector icon set packed into an atlas, replacing per-button sprites.
6. **Input**: keyboard focus and navigation, and consistent hover, pressed and disabled states.

## Phases

### Phase 0: design language and inventory

- Walk every existing panel and record what it shows and does, grouped by where it will live in the new
  layout. Correct the mock-ups where they got the game wrong.
- Extend the mock-ups to cover: Build mode, House mode, the person page and lot page, inbox and messaging,
  the map view and its search, the options dialogs, and one representative object plug-in interface.
- Settle the theme values and the icon set.
- Decide how the layout behaves from 800×600 up to 4K and ultrawide.

Done when: the mock-ups cover those surfaces and the owner has approved them.

### Phase 1: foundation

Build the six pieces listed above, and prove them by rebuilding **one small real panel** end to end (the
options dialog's audio page is a good size) behind a flag.

Done when: that panel works on Windows (DirectX) and macOS and Linux (OpenGL) at 100%, 150% and 200% scale,
with keyboard and mouse.

### Phase 2: the in-lot shell

The surfaces every player sees all the time, in this order:

1. Live mode: Sim card, needs, Sims on the lot, mode tabs, camera, clock and action queue.
2. Chat panel and chat history.
3. Buy and Build catalogues and the object detail pane.
4. House mode.
5. Pie menu styling (behaviour unchanged).

Done when: a full play session on a lot is possible with the new shell and no classic panel needs opening.

### Phase 3: people, places and messages

Person page (the Sim panel), lot page, relationships, bookmarks, inbox and message windows, neighbourhood
pages, the map view's controls and search.

### Phase 4: front of house

Login, Sim selection, loading and transition screens, the options dialogs, alerts and confirmations.

### Phase 5: the long tail

The 39 object plug-in interfaces and the remaining tools (city painter, upgrades, admin and debug panels).
These are converted from a written recipe produced at the end of Phase 2, one family at a time. Some may
only be re-skinned (new panel chrome around the existing contents) rather than rebuilt; decide per family.

### Phase 6: switch over

The new interface becomes the default. The classic one stays selectable for at least one release, then the
sprite-skin code paths that nothing uses are removed.

## How the work is split

- **Design-critical and foundation work** (Phases 0 to 2, and the first panel of each later family) runs in
  Opus sessions, one at a time on the framework files.
- **Recipe conversions** (most of Phases 3 to 5) run in Sonnet sessions: one panel family per session, each
  in its own worktree and its own pull request, touching only that family's files.
- Two sessions never edit the same files. Changes to `FSO.UI` itself go through one session at a time.
- Every conversion pull request includes before and after screenshots at 100% and 200% scale, and states
  which platforms it was run on.

## Risks and open questions

- **Performance**: panels are cached to render targets today (`UICachedContainer`). The vector-drawn
  surfaces must work inside that cache, and layout must not re-run every frame.
- **Shaders on two backends**: compiled shaders are committed and built by CI on Windows; a local macOS
  build needs CI's OpenGL output. The foundation's shader work follows the same route.
- **Object plug-in interfaces** are the largest single block and the least uniform. Their cost is unknown
  until one is converted.
- **Touch and mobile** are not a target. The iOS and Android projects are not maintained here.
- **Localisation**: Rubik lacks Greek, Thai and Vietnamese accents; those fall back to the original font and
  look mixed. A matching fallback font is needed before the overhaul ships to those players.
- **Open**: the minimum supported window size, and whether the classic interface is kept permanently as an
  option or retired after the switch.
