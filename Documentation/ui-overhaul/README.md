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

`inventory.md` records every existing panel: what it shows, what the player can do in it, how it opens and
where it should live in the new layout. It also lists the panels that could not be classified and the
corrections made to the first mock-ups.

`mockups/theme.html` compares the theme directions against TSO's own colours and holds the chosen one,
Modern slate, with its Light and Dark variants.

`mockups/index.html` holds eleven screens at the game's 1024×768 window size, drawn over a real lot
screenshot (or a drawn stand-in for the city map):

1. **Live mode**: the round control panel becomes anchored groups. Sim card, mode tabs (Live, Buy, Build,
   House), the eight needs and the other Sims on the lot (shown together, side by side) along the bottom;
   camera, floors, walls, 2D/3D and direct control bottom right; chat with its channel tabs on the left;
   inbox, bookmarks, friendship web, map, help and options top right; action queue under the clock.
2. **Buy mode**: a catalogue drawer with categories by function or by room, catalogue or inventory, search,
   paging, eyedropper and sledgehammer, the object counter, and a detail pane for the selected object.
3. **Sim panel** (your own person page): Bio, Skills (with the per-skill locks), Jobs, Relationships and
   Options as one side sheet.
4. **Build mode**: the same drawer with the twelve build categories; Roof shown with its pitch control.
5. **House mode**: lot settings as a drawer with a page list; Admit and ban shown.
6. **Person page for another Sim**: relationship both ways, and the actions (message, find, visit, admit,
   ban, invite, bookmark, ignore) at hand.
7. **Lot page**: a side sheet over the map.
8. **Inbox and messages**: sortable inbox, a letter window, an IM window and the tray of minimised windows.
9. **Map view**: search (people, property, neighbourhood) and Top 100, category highlight chips, the five
   zoom levels.
10. **Options**: one settings window joining the graphics pages with sound and chat.
11. **Object plug-in**: the pizza maker docked above the live-mode bar.

To view it, serve the repository root and open the page (it loads Rubik from Google Fonts and the chat font
from the content sources):

```bash
python3 -m http.server 8737
```

Then open `http://localhost:8737/Documentation/ui-overhaul/mockups/`.

Caveats: portraits and object thumbnails are placeholders, and the names and numbers are invented. The
original panels lay themselves out from the game's own UI scripts, which are not in the repository, so the
inventory describes them from the code rather than from screenshots.

### Design decisions (December 2026)

The owner's answers to the first round of questions:

1. **Options is the gear icon**, opening one settings window as mocked. Four mode tabs stay.
2. **Friends, bookmarks and the ignore list** probably merge into one "People" sheet with three tabs.
3. **Empty House mode pages** (House info, Statistics, Log, Bills) stay visible but greyed out, to be
   filled in one day.
4. **Object plug-ins** dock above the live-mode bar so needs stay visible, and the player can **drag them
   elsewhere**. (In the original you had to hide the plug-in to see your needs.)
5. **Map zoom** can be simple: +/- with a dropdown that keeps the five original steps.
6. **The lot page lists who is there now**, by name, but only Sims whose privacy setting lets you find them
   (the existing "Find Sim" privacy switch on the person page). Sims who hide are counted, not named, so the
   page cannot be used to track where someone goes.
7. **Chat history stays a free window** that can also snap to a fixed docking position (left edge by
   default).
8. **Minimum window size is 1024×768.** 800×600 is no longer a target for the new interface.
9. **Person page actions move to the footer.** For another Sim the old Options tab goes: Message, Find on
   map and Visit lot are footer buttons, Admit, Ban and Invite sit in a "Your lot" card, Bookmark is the star
   in the header and Ignore a link (screen 6). The page keeps Bio, Skills, Jobs and Relationships.
10. **Simple interaction animations.** Controls and panels respond with short, light motion (see "Motion"
    under the foundation). Nothing flashy, nothing that slows the player down.
11. **Theme: Modern slate** (7 December 2026, `mockups/theme.html`). Chosen over three other directions
    (Indigo plastic, Night glass, Classic slate) as the best of all of them:
    - **Colour** is The Sims Online's own, a step deeper and cleaner: a slate-blue frame (#42618C) with a
      dark ring, content in a recessed tray (#354F75), TSO's cyan button (#05A3D8) as the one accent and
      its royal blue (#145FA9) as the secondary button, pale yellow (#EAE899) for titles and button labels,
      warm white (#F6F4E8) for body text. The logo's colours are set by decision 12.
    - **Shape** follows TSO: chunky rounded corners, buttons set in recessed wells, recessed fields, tracks
      and trays.
    - **Light** is on the edges, not a gradient: each button has an opaque face with a crisp rim along its
      top in a lighter tint of its own colour, thinning out round the corner curves; windows have a light
      top rim and a dark bottom rim. No iOS-6 gloss band.
    - **Light and Dark**: Dark keeps the same shapes and accent on a deep slate (#27395A, tray #1B2944). A
      player setting, with the launcher's light and dark modes to follow.
    - **Translucency** stays available where it helps: windows are opaque by default, with a
      "Translucent windows" setting (80% over a blurred game) and a glass value for HUD pieces and chat.
    - **Colour space**: the hex values above are used as they are. Checked side by side on a Mac, the
      game shows its colour values the same way the mock-up page does, so no conversion is applied.
12. **Brand colour: Bridge cyan** (7 December 2026, `mockups/brand.html`). The launcher's teal (#3FD9D0)
    clashed with the Dark interface on the login screen, so the brand moves to a cyan between that teal and
    TSO's button cyan. The plumbob greens and white stay as they are.
    - Accent #3FD9D0 becomes #34C6E3; the ring gradient #6FF0E6 to #2FB8C4 becomes #7BE6F7 to #1FA6D8.
    - The navy tile and ink move towards the interface's slate: #16314F, #0E2138 and #0A1626 become
      #22375A, #16253F and #0E1828.
    - The login map (also behind Select a Sim) is hue-rotated 24 degrees and desaturated to 70%, so its water sits
      in the slate's grey-blue instead of teal (first tried at 12 degrees and 88%, which still read teal).
    - The game's login wordmark and map are recoloured on the UI-kit branch. Recoloured copies of the brand
      files are drafted for review; the branding repository itself changes only once they are approved.

### Open design questions

1. **Icon set**: the icon style used in the mock-ups is a starting point; confirm it or commission a set.
   (The theme is settled: decision 11.)
2. **Large screens**: how the layout grows at 4K and ultrawide (scale everything, or keep panels at a fixed
   size and add space).
3. **Plug-in rebuilds**: which plug-in families get rebuilt rather than re-skinned in Phase 5.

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
7. **Motion**: simple animations for interaction, built on the existing `UITween` (which already animates
   any numeric property with easing, and is used in a dozen panels today). Durations and easing live in the
   theme. The first set:
   - buttons, tabs and list rows fade their colour on hover and dip slightly when pressed;
   - side sheets and drawers slide in from their edge; windows and dialogs fade and grow a little on open;
   - the active tab's highlight slides to the new tab; need and skill bars ease to their new value;
   - toasts and new-mail badges pop in; queue items keep their current slide-in from the pie menu;
   - a dragged plug-in panel or chat window snaps to its docking position.
   Every animation stays under about 200 ms, never blocks input, and can be turned off with a "reduce
   motion" setting.

## Phases

### Phase 0: design language and inventory

- Walk every existing panel and record what it shows and does, grouped by where it will live in the new
  layout. Correct the mock-ups where they got the game wrong.
- Extend the mock-ups to cover: Build mode, House mode, the person page and lot page, inbox and messaging,
  the map view and its search, the options dialogs, and one representative object plug-in interface.
- Settle the theme values (done: decision 11) and the icon set.
- Decide how the layout behaves from 1024×768 (the minimum) up to 4K and ultrawide.

Done when: the mock-ups cover those surfaces and the owner has approved them.

**Status: mock-ups approved by the owner on 5 December 2026** (all eleven screens in `mockups/index.html`).
The open design questions above are not yet answered.

Progress (December 2026): the inventory and the mock-ups for all of the surfaces above are done and
waiting for approval; the theme values, the icon set and the large-screen behaviour are still open (see "Open
design questions").

### Phase 1: foundation

Build the seven pieces listed above, and prove them by rebuilding **one small real panel** end to end (the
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
  surfaces must work inside that cache, and layout must not re-run every frame. Animations should move,
  fade or scale the cached image of a panel rather than redraw its contents each frame; a hover effect that
  invalidates a whole panel's cache would cost more than it is worth.
- **Shaders on two backends**: compiled shaders are committed and built by CI on Windows; a local macOS
  build needs CI's OpenGL output. The foundation's shader work follows the same route.
- **Object plug-in interfaces** are the largest single block and the least uniform. Their cost is unknown
  until one is converted.
- **Touch and mobile** are not a target. The iOS and Android projects are not maintained here.
- **Localisation**: Rubik lacks Greek, Thai and Vietnamese accents; those fall back to the original font and
  look mixed. A matching fallback font is needed before the overhaul ships to those players.
- **Open**: whether the classic interface is kept permanently as an
  option or retired after the switch.
