# UI inventory (Phase 0)

Status: written December 2026 from `main`, by reading the code under `TSOClient/tso.client/UI`. It records what
each existing panel shows, what the player can do in it, how it is opened, and where it should live in the new
layout. The mock-ups in `mockups/index.html` follow this file; the corrections made to the first three are
listed at the end.

Limits of this pass:

- Most panels lay themselves out from the original game's `.uis` scripts and string tables, which ship with
  the TSO install and are not in the repository. Positions and some captions are therefore described from the
  code (control names, string ids) rather than seen on screen.
- String ids are given as `table/id`. Tables starting with `f` are OpenSO/FreeSO tables in
  `TSOClient/FSO.Content.TSO/Content/UI/uitext/english.dir`; the plain numbered tables come from the game.
- "New home" is a proposal for the overhaul, not a decision.

## How the in-lot interface is put together

`CoreGameScreen` builds the HUD once and keeps it for both the city and the lot:

| Element | What it is |
| --- | --- |
| `UIUCP` | The round control panel, bottom left: mode buttons, money, clock, camera, floors, walls, zoom, inbox, help, bookmarks, friendship web. |
| `UIGizmo` | The map navigator, bottom right: property filters, search, Top 100 lists, and a picture of your Sim (`UIGizmoPIP`). |
| `UIGameTitle` | City or lot name strip at the top, with a server-info button and a cancel button for Town Hall placement. |
| `UIMessageTray` | Minimised message and IM windows, top right. |
| `UINetStatusTray` | Reconnect and mesh-download status. |
| Hidden windows | `UIPersonPage`, `UILotPage`, `UINeighPage`, `UIBookmarks`, `UIRelationshipDialog`, `UIInbox`, archive user list. Each opens through `CoreGameScreenController`. |

The city and the lot are one zoom axis (`CoreGameScreen.ZoomLevel`): levels 1 to 3 are close, medium and far
on a lot; 4 is the neighbourhood view and 5 the whole city. Zooming out past 3 cross-fades to the map.

On a lot, `UILotControl` adds the action queue, the chat panel, the object query panel, the object holder
(the thing you are buying or moving), the donator dialog on community lots and the object plug-in host.

## 1. Always on screen in a lot

### Control panel (`UIUCP.cs`)

- **Shows**: clock, money (flashes on change), five mode buttons, floor up/down, the walls mode
  (down, cutaway, up, roof; `UISelectHouseView` popup), rotate left/right, zoom in/out, the five city zoom
  levels (close, medium, far, neighbourhood, world), and buttons for inbox ("phone", flashes on new mail),
  help (hint window), bookmarks and friendship web. On archive servers the budget button becomes a user list.
- **Modes**: Live (F1), Buy (F2), Build (F3, needs build permission), House (F4), Options (F5). There is no
  Skills or Friends mode. Buy, Build and House are only possible on a lot. Leaving Buy or Build with changes
  sends `VMNetLeaveBuildBuyCmd` and uploads a new lot thumbnail.
- **Keys**: F1 to F5, `,`/`.` rotate, `+`/`-` zoom, Page Up/Down floors.
- **New home**: split into anchored groups: Sim card and mode tabs bottom left/centre, camera cluster bottom
  right, navigation icons top right, clock top left. Options becomes the gear icon rather than a mode tab.

### Live mode (`UILiveMode.cs`)

- **Shows**: your Sim's head (`UIVMPersonButton`, click centres the camera on them), the mood button, the
  eight needs (Hunger, Comfort, Hygiene, Bladder, Energy, Fun, Social, Room; `f102`), and `UIPersonGrid`.
- **People on the lot** (`UIPersonGrid`): a paged 9×2 grid (4 columns at 800×600) of every Sim and pet on
  the lot **except you**, with previous/next page buttons. Each head is framed by permission (visitor,
  roommate, build roommate, owner/"house leader", admin) and carries a mayor badge where it applies. Click
  centres the camera; hovering a pet shows its needs (`UIMotiveTooltip`). There is no invite button here.
- **Also**: Direct Control toggle (F10, `f100/7`, only where first person is allowed), 2D/3D toggle
  (F12, `f100/13`), and the job status bar on job lots (round/break icon, `m:ss` timer, cycling job messages).
- **Hosts** the object plug-in panel (see section 6) above itself.
- **New home**: bottom bar with Sim card, needs and "on this lot" side by side (owner requirement).

### Action queue (`UIInteractionQueue.cs`)

- **Shows**: one icon per queued action (the target object or person), tooltip with the action name, the
  first item highlighted, cancelled items greyed. Some actions show Accept/Decline buttons while waiting for a
  result.
- **Do**: click an item to cancel it. Idle entries are hidden.
- **New home**: top left under the clock, as now in the first mock-up.

### Chat (`UIChatPanel.cs`, `UIChatDialog.cs`, `Chat/`)

- **Balloons** above Sims (`UIChatBalloon`), pushed to the screen edge with the speaker's name when off
  screen; ignored Sims are hidden.
- **Quick chat**: Enter opens an invisible line, Enter sends, Esc clears. `!` starts a cheat command.
- **History window** (Ctrl+H): draggable and resizable, opacity from settings, last 100 events, optional
  timestamps, join/leave lines, text-to-speech. Font size Ctrl+= / Ctrl+-.
- **Channels** (`UIChatCategoryList`): tabs for the lot's channels. Defaults are "Chat" (`f113/9`) and an
  admin-only "Admin". Owners can add (`+`), edit and delete channels: name, description, colour, TTS, "show
  by default", and view/send permissions (Visitors, Roommates, Build-Roommates, Owner Only).
- **Property Log** (Ctrl+P, `UIPropertyLog`): a separate list of building edits, reusing the chat window.
- **Emoji suggestions** (`UIEmojiSuggestions`) on chat, IM, letters and bulletin posts.
- **New home**: chat panel on the left with channel tabs, the history inline; the Property Log as a tab for
  roommates and the owner.

### Pie menu (`UIPieMenu.cs`) and object holder (`UIObjectHolder.cs`)

- Pie menu: radial menu of interactions around a live 3D head of your Sim; sub-menus from `/` in names;
  yellow items; more than eight items stack. Behaviour stays; only styling changes (plan, Phase 2).
- Object holder: rotate, Esc cancels, Delete sells back, `I` sends to inventory; sale price dialog
  (`UIAsyncPriceDialog`).

### Object detail (`UIQueryPanel.cs`)

- **Opens** when you click an object in Buy or Build mode, or select a catalogue item.
- **General tab**: name, thumbnail, description, price (with a donation discount on community lots), the
  lot categories it suits (`f115/73-82`), need ratings as numbers (e.g. Comfort 3), and the skills it builds.
- **Specific tab** (placed objects): owner, value, crafter, wear bar, Sell back, send to inventory, and the
  for-sale controls (put up for sale, edit price, cancel sale, buy). An Upgrade button opens the upgrade list
  (`Upgrades/`).
- **New home**: the detail pane on the right of the catalogue drawer, with General and "This object" tabs.

## 2. Buy, Build and House

### Shared catalogue (`UIAbstractCatalogMode.cs`, `Controls/Catalog`)

Paged grid with previous/next and a page slider, a search box (`UICatalogSearchPanel`, toggled by a
magnifier), the eyedropper and sledgehammer (only for build roommates and up), and the object counter
"N/limit Objects" (white → yellow → red; "donation mode" text on community lots). There is no sort control.

### Buy mode (`UIBuyMode.cs`)

- **Categories by function**: Seating, Surfaces, Appliances, Electronics, Skill, Decorative, Misc, Lighting,
  Pets. **By room** (toggle): Living, Dining, Bedroom, Study, Kitchen, Bathroom, Outside, Misc.
- **Inventory**: your own inventory as a catalogue. Visitors and plain roommates can only use inventory;
  only build roommates and up can buy, place and sell.
- **Community lots**: the donator list (`UIDonatorDialog`) shows while in Buy or Build.
- **New home**: catalogue drawer (mock-up 2).

### Build mode (`UIBuildMode.cs`, `LotControls/`)

- **Categories**: Terrain, Water, Walls, Wallpaper, Stairs, Fireplaces, Plants, Floors, Doors, Windows, Roof,
  Hand (pick up and move), and Debug (only with the debug flag).
- **Tools behind categories**: Terrain holds Raise/Lower, Flatten and Grass; Walls holds wall, picket fence,
  iron fence, privacy fence and banister; Wallpaper, Floors (pool tiles go to Water) and Roof hold styles.
  Roof adds a pitch slider with steep/shallow buttons.
- **Tool classes**: `UIWallPlacer`, `UIWallPainter`, `UIFloorPainter`, `UIRoofer`, `UITerrainRaiser`,
  `UITerrainFlatten`, `UIGrassPaint`, `UISledgehammer`, `UIEyedropper` (switches to the right painter after
  sampling).
- **New home**: same drawer as Buy, with a tool row for the active category (mock-up 4).

### House mode (`UIHouseMode.cs`)

Eight buttons, each opening a sub-panel in the same strip:

| Button | Content | State on `main` |
| --- | --- | --- |
| House info | nothing | does nothing |
| Statistics | `UIStatsPanel` | disabled |
| Roommates | `UIManageDonatorDialog`: roommates/donators with a "can build" check each | works |
| Log | `UILogPanel` | disabled |
| Admit/Ban | Admit all / Admit list / Ban list / Ban all, two paged name lists | works |
| Environment | `UIEnvPanel`: ambient sounds only (Animals, Mechanical, Weather, People, Loops, Themes); lighting and time-of-day are hidden stubs | works |
| Bills | none | disabled |
| Lot size | `UIBuildableAreaPanel`: size and floors +/-, tiles, cost, roommates needed, preview, Accept | works |

- **New home**: a lot-settings drawer with a left list of pages (mock-up 5). Whether to show the disabled
  pages at all is an open question.

## 3. People

### Person page (`UIPersonPage.cs`)

- **Opens** from any person button (live mode, gizmo, search, bookmarks, friendship web, inbox). Draggable,
  collapsed or expanded.
- **Header**: name, 3D Sim (`UISim`), rim colour by relationship (self, friend ≥ 60, enemy ≤ −60, neutral;
  dimmed when offline), "Sim since" date and age in days, founder or staff badge, friendship-web button.
- **Tabs**:
  - *Description*: bio, editable on your own page.
  - *Accomplishments*: sub-tabs **Skills** (Mechanical, Cooking, Charisma, Logic, Body, Creativity, each a bar
    with a per-skill **lock level** that only you can change; "N of M lock points used", where M grows with
    age) and **Jobs** (current job and level, other titles).
  - *Relationships* (not on your own page): Outgoing/Incoming, daily and lifetime bars.
  - *Options*: Admit and Ban check boxes (for your lot), Invite to move in or Kick out (if they are your
    roommate; on your own page it is "move out"), Ignore, Message (IM, needs them online), Find Sim on the
    map (on your own page: privacy on/off), Find House (their lot page), Bookmark. Moderators also get the
    mod menu (`UIModMenu`).
- **New home**: right side sheet (mock-up 3 for yourself, mock-up 6 for another Sim).

### Friendship web (`UIRelationshipDialog.cs`)

- Toggled from the UCP and the person page. A three-column name list with Incoming/Outgoing, sort by
  Friends, Enemies, Almost-Friends, Almost-Enemies, Roommates (`f106`), a search box, and "Friends N -
  Enemies N" summary. Double-click opens the person page.
- **New home**: the "Friends" list in the navigation (people icon) as a side sheet, together with bookmarks.

### Bookmarks (`UIBookmarks.cs`)

- Two tabs: **Sims** (bookmarks) and **Ignore** (the ignore list). Online first. Double-click opens the
  person page.
- **New home**: merge with the friendship web into one "People" sheet with tabs Friends, Bookmarks, Ignored.

## 4. Places and the map

### Map navigator (`UIGizmo.cs`, `UIGizmoPIP.cs`)

- **Three views**, expandable/collapsible:
  - *Filters*: highlight lots on the map by category: Welcome, Money, Skills, Services, Entertainment,
    Shopping, Romance, Games, Offbeat, Residence, Community, and "Where I've been".
  - *Search*: tabs People, Property, Neighbourhood; a text box; exact (narrow) and wide search; results list,
    double-click opens the page.
  - *Top 100*: a list of rankings and their results, for Sims or lots.
- Picture of your Sim; clicking it opens your person page.
- City camera: drag to pan, wheel or the UCP zoom levels, edge scroll; Tab for a free 3D camera.
  Map waypoints mark "You are here" and "Your house here".
- **New home**: map mode HUD (mock-up 9): search panel top left, zoom levels bottom right.

### Lot page (`UILotPage.cs`)

- **Opens** from a lot click on the map, search results, the person page's Find House, bulletin posts.
- **Shows**: thumbnail (click to join), name (owner can rename, `UILotPurchaseDialog`), neighbourhood link
  (opens the neighbourhood page), category icon (owner can change, `UILotCategoryDialog`), value, occupant
  count, owner head and roommate heads, skill gameplay mode (`f109`, owner can change while offline,
  `UILotSkillModeDialog`), description (owner can edit), job-lot description, and the join button with
  reasons when joining is refused (`190/30-31`, `f115/93`). It lists roommates, not current visitors; the
  visitor scroll buttons are shown but fill nothing.
- **New home**: left side sheet over the map (mock-up 7).

### Neighbourhood page and its family (`Neighborhoods/`)

- `UINeighPage`: tabs Description, Lots (top overall / by category, top-10 podium), People (activity, famous,
  infamous), Mayor (rating, actions; Town Hall placement, ordinances; moderator actions). Opens from the map,
  search and the lot page.
- Bulletin board (`UIBulletinDialog`, `UIBulletinBoard`, post summaries, `UIBulletinPost`, property
  attachment): read and write posts. Opens from the neighbourhood page or the bulletin-board object.
- Elections and ratings (`UINominationSelectContainer`, `UIVoteContainer`, `UIRatingContainer`): modal flows
  started from election mail and the Mayor tab.
- Donators: `UIDonatorDialog` (shown in Buy/Build on community lots) and `UIManageDonatorDialog` (House mode).
- **New home**: neighbourhood page as a tabbed side sheet like the lot page; bulletin as a card feed; votes
  and ratings stay modal. Not mocked up in this pass.

## 5. Messages

### Inbox (`UIInbox.cs`, `MessageStore/`)

- Draggable window. Columns: type icon, subject, sender, time, with sort buttons for each (and by type and
  sub-type). Message types: letter, vote, club, Maxis/CSR, game, property, neighbourhood, call, each with its
  own colour. "N messages, M unread" summary. Delete. **Message** opens a recipient picker (name search) and
  then a new letter.
- **New home**: inbox side sheet or window with a sortable list (mock-up 8).

### Message window (`UIMessageWindow.cs`), tray and controller

- One window, three modes: **IM call** (history, entry, Send; needs the other Sim online), **write letter**
  (subject, body, Send) and **read letter** (read-only, Respond). Special mail (nominations, votes) adds an
  action button (`f119`). Windows minimise to `UIMessageTray` icons.
- **New home**: floating windows as now, minimised into a tray under the navigation icons (mock-up 8).

## 6. Object plug-in interfaces (`EODs/`, 39 files)

**How they work**: the server sends `eod_enter` with a plug-in id; `UIEODController` creates the panel and the
live-mode panel shows it above itself with shared chrome. The plug-in picks its frame through
`EODLiveModeOpt`: height (Normal, Tall, TallTall, ExtraTall, Trade), length (Short, Medium, Full, None), tip
text (None/Short/Long), timer (None/Normal/Straight), 0-2 chrome buttons, and whether it can expand. The chrome
supplies help, close, expand/contract and a tab that hides the panel showing the object's thumbnail. Close
usually cancels the Sim's interaction.

Families:

| Family | Members | Player sees and does |
| --- | --- | --- |
| Casino | Blackjack, Hold'em, Roulette, Slots | Seats, cards or reels, chip buttons, bet totals; game buttons (Hit/Stand/Double/Split, Call/Fold, spin). Owners get a shared settings panel (`UIManageEODObjectPanel`: odds, on/off, min/max bets, balance, cash out). |
| Job minigames | Pizza maker, Paper chase, Two-person maze, Band | Lobby of player heads with roles, a few large action buttons, tip text with the round state, timer, payout. |
| Head-to-head tabletop | War game, Draw-a-card | Two player slots and unit buttons; draw-a-card has the biggest owner editor (title, description, card list, odds). |
| Gameshow | Buzzer base, Player, Host | Big buzzer and score for players; the host panel (1,600 lines) has per-contestant buzzers, scores, timers, rules and an options page. |
| Music and dance | Dance floor, nightclub dance floor, DJ station | Grids of dance or pattern buttons, team medallion. |
| Clothing | Rack (buyer), rack (owner), dresser, trunk | Outfit browser with try on/buy or accept; owner stocks and prices. |
| Owner configuration | Signs, permission door, scoreboard, timer, property select | Text boxes, permission check boxes, number spinners, colour pickers, search lists. |
| Trade and information | Secure trade, newspaper, bulletin | Trade: two players, inventory grid, money, accept states. Newspaper: tabs and charts. Bulletin: just opens the bulletin dialog. |

- **Representative**: the pizza maker (mock-up 11). Normal-to-tall frame, tip text, timer, four player slots
  with role skills (Body, Charisma, Cooking), three ingredient cards.
- **New home**: a panel docked above the live-mode bar, so needs and the Sims on the lot stay visible
  underneath. Owner settings could become a shared "object settings" sheet.

## 7. Options (`UIOptions.cs`, `UIGraphicsOptionsDialog.cs`)

- The Options mode strip has: **Graphics** (opens the separate graphics dialog), **Chat** (called "Profanity"
  in code: text-to-speech Disable/Allow/Force, TTS pitch, your chat colour, timestamps on/off, chat window
  opacity), **Sound** (Effects, Music, Voice, Ambience sliders), **Select Sim** (leave to Sim selection, with a
  confirmation) and **Exit** (`UIExitDialog`: re-login, exit, cancel).
- The graphics dialog already has a left list of pages: Display (2D/3D, UI scale via `UIDPIScaleDialog`, edge
  scrolling), Performance (VSync, frame limit, render scale, dynamic resolution, upscaler, sharpening),
  Quality (anti-aliasing, shadows, advanced lighting, directional light, complex shaders, texture
  compression), Effects (bloom, motion blur, ambient occlusion, weather, 3D transitions), World (surroundings,
  city shadows, skybox) and a hidden Debug page.
- **New home**: one settings window with every page in the left list: Display, Performance, Quality,
  Effects, World, Sound, Chat, plus Select Sim and Exit at the bottom (mock-up 10).

## 8. Front of house (`Screens/` and login panels)

| Screen | Pieces | New home |
| --- | --- | --- |
| Install, version patch, loading | `TSOInstallScreen`, `UIWebDownloaderDialog`, `UIZipExtractDialog`, `TSOVersionPatchScreen`, `LoadingScreen`, `UISetupBackground` | Phase 4 boot flow |
| Login | `UILoginDialog` (user, password, login, exit, create account), `UIRegistrationDialog` (email, code, name, password), `UILoginProgress`, `UILoginScrim`, sandbox button | Phase 4 |
| Sim selection | `PersonSelection` (three slots, enter, new, delete, edit, credits, exit), `UICitySelector`, `ArchivePersonSelection` | Phase 4 |
| Create-a-Sim | `CASScreenV2` (modern), `PersonSelectionEdit` (classic) | already has a modern version |
| Transitions | `TransitionScreen`, `UIJoinLotProgress` | Phase 4 loader |
| Sandbox | `SandboxGameScreen`, `UISandboxSelector`, `UINeighborhoodSelectionPanel` | lot HUD without the city |
| Credits | `Credits`, `UICreditsPanel` | Phase 4 |

## 9. Alerts, small dialogs and the rest

- Modal flows: `UIBonusDialog` (visitor bonus history at login), `UITimeOutDialog` (idle kick countdown),
  `UIAsyncPriceDialog`, `UILotPurchaseDialog`, `UILotCategoryDialog`, `UILotSkillModeDialog`, `UIExitDialog`,
  generic `UIAlert`. New home: one alert/confirm component (Phase 4).
- `UIGameTitle` and `UINetStatusTray`: top-centre title and a status toast.
- Admin and creator tools: `UIModMenu`, `UIDebugMenu` (Ctrl+F1), `CityPainter/` (city editor, only with the
  editor flag), `UICheatHandler` (chat commands), archive user list. New home: Phase 5, restyled only.
- `WorldUI/` (speech, thought and money balloons above Sims): world-space, unchanged.

## Could not classify

- `LotScreen.cs`, `LotScreenNew.cs`: entirely commented out.
- `EALogo.cs`, `MaxisLogo.cs`, `Controls/UIAvatarThumbnail.cs`: nothing constructs them.
- `EODs/UICooldownEventEOD.cs`: no panel, only alerts with hard-coded English; looks like a test.
- `EODs/UIDebugEOD.cs`, `EODs/Archetypes/UIBasicEOD.cs`, `EODs/Utils/UIEODLobbyController.cs`: unregistered,
  unused or empty.
- `UIHouseMode` "House info", "Statistics", "Log" and "Bills" pages, and the lighting and time-of-day pages of
  `UIEnvPanel`: buttons exist, contents do not.
- `TSOClient/FSO.UI/Panels/LotControls/` holds copies of the build tools under the same namespace as the
  `tso.client` versions. Whether they compile and which one wins was not checked.
- Controllers with no visible chrome (not panels): `UILotControl`, `UIObjectHolder`,
  `UILotControlTouchHelper`, `UITerrainHighlight`, `UISortedContainer`, `UIMessageController`,
  `UIAvatarDataServiceUpdater`, `MessageStore/`.

## Corrections made to the first three mock-ups

Live mode:

1. Mode tabs were Live, Buy, Build, House, **Skills, Friends**. Skills and Friends are not modes; they live in
   the person page and the friendship web. The tabs are now Live, Buy, Build, House, and Options is the gear.
2. "On this lot" listed **you** as the owner. The real list leaves you out. It now shows the others only, with
   their role (owner, roommate, build roommate, admin), a mayor badge, pets included, and page arrows instead
   of "See all".
3. Removed the **"+ Invite"** cell: inviting is done from the person page, not the lot list.
4. Added the missing controls: Direct Control and the 2D/3D toggle, the four wall modes, the help button and
   the friendship-web button (the people icon was ambiguous).
5. Chat tabs were Property, Private, Log. The real tabs are the lot's chat **channels** (Chat by default,
   Admin for admins, plus owner-made ones with `+`); private messages are separate IM windows. The Property
   Log is a building-edit log, kept as a tab only for roommates.

Buy mode:

6. Categories were wrong (there is no Plumbing; "Skill & job" is "Skill"). Now: Seating, Surfaces,
   Appliances, Electronics, Skill, Decorative, Misc, Lighting, Pets, with the **By room** toggle and the
   **Inventory** tab.
7. Removed the **sort** chip: the catalogue has no sorting. Added the page controls, the eyedropper and
   sledgehammer, and the object counter.
8. The detail pane showed **need pips and upkeep**. The game shows numeric need ratings, the lot categories the
   object suits and the skills it builds, and has no upkeep. There is no "Place" button: picking a catalogue
   item picks up the object. Sell, inventory and sale controls belong to a placed object's "This object" tab.
8a. The camera controls were missing in Buy mode, though rotating, zooming and changing floor are needed
    while placing objects. They are now a strip above the drawer (also in Build mode).

Sim panel:

9. Tabs were Needs, Skills, Friends, Career, Bio. The real person page has Description, Accomplishments
   (Skills and Jobs), Relationships and Options; Relationships is disabled on your own page and needs are not
   on it. Now: Bio, Skills, Jobs, Relationships (greyed), Options.
10. **Skill locks** were shown as free-floating chips ("Charisma · 8", "+ Add lock"). They are a lock level on
    each skill's own bar, set with the bar, against a total that grows with age. Now each skill row has its
    lock control and the header shows "12 of 20 lock points used".
11. "Closest friends" and **money** were removed (not on the person page). Message is disabled on your own
    page; "Find on map" becomes the privacy toggle there.
