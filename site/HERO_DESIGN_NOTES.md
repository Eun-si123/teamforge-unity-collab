# TeamForge — landing page design notes

Design revisions are recorded here, oldest first:

- **2026-11-23** — comic-poster hero, then a progressively simplified two-editor hero after desktop and mobile corrections.
- **2026-12-05** — the "editor surface" redesign, which replaced that poster treatment.
- **2026-12-05 (later)** — the live two-Editor Scene in the first screen, light/dark themes.
- **2026-12-05 (revision 3)** — the editor vocabulary carried below the fold.
- **2026-12-05 (revision 4)** — take over the hero: direct Cube movement, the square phone capture, the Cube mark.
- **2026-12-05 (revision 5)** — display type from the reviewed prototype.
- **2026-12-05 (revision 6)** — the real capture is the hero; the reading pages join the same design (the last section; current).

## Brief and source truth (2026-11-23)

The user asked for an "Unslop" redesign with a superhero-like, high-impact hero landing page. TeamForge is a **Unity Editor real-time collaboration prototype**, not a complete multiplayer product. The design must not alter Unity synchronization code, demo semantics, the 21-locale homepage translation anchors, validation warnings or source-control messaging.

## Design inspiration, independently checked

- [Land-book](https://land-book.com/) — gallery of authentic landing pages, bold type, color-contrasting hero layouts and editorial rhythm.
- [Zed](https://zed.dev/) — developer-product experience grounded in visible real UI.
- [Awwwards](https://www.awwwards.com/) and [gaming hero examples](https://dribbble.com/shots/14534343-God-of-War-Cinematic-Hero-Landing-Page) — cinematic pacing, oversized display type and a single focal illustration.

No external images, IP characters, fonts or source code were copied. Existing TeamForge source markup, scene/cube illustration and recorded Unity demo remain first-party assets. The heroic visual is an original hard-edged CSS composition, not a licensed superhero property.

## What changed

The homepage uses midnight navy, paper-colored text and industrial orange instead of neon-lime glow. The first-screen editorial hierarchy communicates real-time collaboration with a poster-like headline, clean CTA, an original flat geometric forged-cube illustration and restrained development-state label. Repeated scrolling marquees, reactor bloom, ray glow, rotating gradients and scroll theatrics are removed. The illustration works with JS disabled.

The page alternates paper/light and dark factual sections, preserving the lightweight Cube demo, verified actual Unity capture, capability limitations, source-control workflow and AGPLv3/community links. The demo visual palette is adapted without replacing its JavaScript or runtime CSS. The source HTML is intentionally **unchanged**, because its complete blob hash is review-pinned for all 21 translations. RTL placement keeps the focal illustration away from the text column. Reduced-motion users receive no reveal transitions.

## Evidence required

- Site tests: homepage, locale-picker, translations, interactive Cube demo.
- Source DOM section IDs, English source text, SEO metadata and all 21 translation review pins unchanged.
- Visual: desktop 1440px, mobile 390px, Korean and Arabic/RTL check. No unintended clipping or horizontal scroll.
- Functional browser: clickable demo controls and fallback mirrored X value, locale picker, navigation and real Unity video source.
- CI/Pages deployment and **published** website verification are separate from in-memory CSS preview.
- No claims that native Unity two-PC field tests were completed; historical video is development evidence only.

This project currently has numerous parallel feature PRs; this site-only change must not merge, rebase, overwrite or misrepresent those changes.

## Production cache follow-up

On merged PR #624, GitHub Pages rebuilt the new homepage.css but a connected Chromium session still used the previous URL's cached neon stylesheet. The measured computed CSS lacked the new --forge-ember token, even though a cache-busted stylesheet request returned the new file. Follow-up #625 versions both homepage.css and homepage-motion.js URLs from the English source. Because TeamForge pins the exact English homepage Git blob for 20 localized landing manifests, all 20 reviewed-source digests are updated to the new hash **only after verifying the entire HTML is byte-for-byte identical except for the two URL query strings**. No translation strings, locale routes, IDs, assets or SEO copy are changed. This is an asset-revision review, not a new machine-translation claim.


## Mobile hero correction (2026-11-23)

User-provided Galaxy browser screenshot showed the original 340px orange geometric "EDITOR 01 / HOST", "EDITOR 02 / GUEST" cube stage consuming almost the entire second mobile screen. This was purely decorative, not a real pair of Unity Editor screenshots or the interactive Cube demo.

At <=760px, the mobile hero is now normal document flow instead of a minimum 860–980px absolutely arranged canvas. The pseudo-3D reactor, rings and cube are hidden, and the same first-party HOST and GUEST labels become a compact, accessible CSS-only two-editor relationship with a centered link arrow. The actual collaboration demonstration below is untouched. The responsive workbench footprint at a 375px CSS viewport shrank from ~340px art to ~77px summary; page hero height from ~982px to ~699px in preview.

The canonical HTML changes only in the stylesheet cache key from forged1 to forged2, with the 20 localized source pins updated after strict one-string replacement verification. No translation strings, site anchors, runtime demo, Unity code or vendor assets change. Mobile 320/360/375/390 widths and old browser cache risk are verified at release.


## Desktop correction — user follow-up (same release)

The user confirmed the strange orange 3-D shape was also **broken on desktop**, not only mobile. The fix now removes the 3-D pseudo-cube/reactor/rings **at every viewport width**. Desktop hero uses one restrained two-editor relationship, with plain cards and a central sync arrow rather than invented fake Unity UI. At tablet (<=1100px) the relationship follows the copy in natural flow; mobile (<=760px) compacts it to ~80px. The demo and real recorded Unity video remain the actual evidence of the product. This supersedes the earlier mobile-only framing; all accepted responsive states must be checked in the real browser.


### Desktop CSS asset revision / locale review

A desktop-specific CSS removal follows the earlier mobile-only CSS revision, which was already deployed. The canonical HTML stylesheet query is incremented forged2 to forged3 to prevent cached mobile-only CSS from persisting. The source HTML is byte-identical except for that single URL. All 20 localized homepage manifests are repinned to the resulting exact source Git blob; no translated content changed. Existing homepage-motion.js version is unchanged.


## 2026-12-05 — "editor surface" redesign (current)

### Why the previous hero was replaced

The owner's report was that the GitHub Pages landing page still read as machine-made
("AI slop"). Reviewed against the calibration in `frontend-design`
(`pickle-skills/skills/frontend-design`) and the Web Interface Guidelines
(`pickle-skills/skills/web-design-guidelines`), the page matched six of the listed
generated-page tells at once:

| Tell | Where it was |
| --- | --- |
| Near-black background with one vermilion accent | `--forge-ink:#0d141a` + `--forge-ember:#ff6342` on every band |
| Broadsheet layout: hairline rules, zero radius, hard offset shadows | `box-shadow:12px 12px 0 #d1cbbf`, `border-radius:0` everywhere |
| Tracked all-caps labels above every heading | `01 / Interactive illustration`, `EDITOR 01 / HOST`, `OPEN SOURCE · AGPLv3` |
| Numbered markers as decoration | `01 /`…`04 /` on sections that are not a sequence |
| One display face at 100 px on six headings | `Impact` stack at `clamp(54px,6.4vw,106px)`, `line-height:.91` |
| Invented placeholder UI | two empty "EDITOR 01 / HOST ↔ EDITOR 02 / GUEST" boxes with no data |

The two decorative blocks (the pseudo-3D reactor with four rings and a scrolling
"BUILD ✳ SYNC ✳ CREATE ✳ TOGETHER" ticker) had already been hidden by CSS instead
of removed, so the source shipped dead art as well.

### The direction

The page now borrows the grammar of the product it describes: a Unity Editor
workspace. That is the subject's own vernacular, so the choices are not
transferable defaults.

- **Surfaces** — neutral graphite (`#232629` page, `#282c30` / `#2e3338` bands),
  not tinted near-black. Hairlines (`#3b4146`) do the structural work.
- **One accent** — steel blue `#9cc0e2` for links, focus and selection only. The
  single product-meaning colour is the green "connected" dot on the status chip.
- **Type** — one family (system UI sans). Headline `600 clamp(37px,4.4vw,57px)`,
  section headings `620 clamp(25px,2.7vw,34px)`, body `15–16.5px/1.68`. Sentence
  case everywhere; no uppercase labels, no tracked-out eyebrows, no mono labels.
- **Structure** — the recorded capture spans the full column directly under its
  annotation, because the two real Unity Editor windows are the strongest thing
  the project owns. Capability and workflow rows are tables of rules, not cards.
- **Removed** — reactor, rings, ticker, skewed brand mark, offset shadows, the
  full-bleed vermilion band, "BUILD BEYOND THE COMMIT." footer type, gradient
  text, `01 /` eyebrow styling (the reviewed copy stays, restyled at 12.5 px as a
  quiet section marker).

### What did not change

- **Copy is byte-identical.** Every English string the 20 published locale
  manifests translate is still present exactly once, so `build_homepage_locales`
  produces the same 21 pages. Only decoration was deleted: the ticker words, the
  two fake editor labels and the reactor's `aria-hidden` markup.
- **Contract items kept:** one `<h1>`, the search-intent H1 rewrite string, demo
  ids (`collabLab`, `moveButton`, `peerMoveButton`, `lockButton`, `resetButton`,
  `loadDemo`, `status`), the user-controlled evidence video (`controls`,
  `preload="none"`, poster), section ids and fragments, the `theme-color` meta.
- **Theme:** the homepage stays a single dark surface by design (the reading
  pages keep their own light/dark preference); `theme-toggle.js` only follows the
  new page colour for native browser chrome.

### Review pins and asset revision

`site/index.html` and `site/theme-toggle.js` are exact reviewed-source pins for the
20 published locale manifests. Both were repinned after verifying, in
`repin-homepage.py`-style review, that (a) all 1,680 published translation anchors
still resolve in the new source, (b) the built-visible text diff removes only the
ticker words and the two fake editor labels, and (c) nothing was added. The
stylesheet query is incremented `forged3` → `forged4` so a cached poster stylesheet
cannot survive the deploy.

### Evidence expected for this revision

- `node --test site/*.test.mjs` (66 tests, including the rewritten
  `homepage-design.test.mjs`), the local Pages build (`build-agent-web.py`,
  `verify-agent-site.py`, `verify-site-experience.py`), `verify_translation_review_pins.py`.
- Real browser: 1920 desktop, 390 mobile, light/dark not applicable (fixed dark
  surface), Arabic/RTL layout, keyboard focus ring, reduced motion.


## 2026-12-05 (later) — the live Scene in the first screen

### What the owner reported

The merged "editor surface" pass was *correct* but still read as a quiet grey
documentation site: the only product evidence on the first screen was a
screenshot further down, the demo illustration sat below the fold, an install
path was not visible at all, and the homepage was pinned dark while the reading
pages had a light/dark preference the visitor could set.

### What changed

1. **The hero is a live scene, not a picture.** Two Unity Editor windows
   (`Editor A`, `Editor B`) share one Scene. In an 18-second loop Editor A
   selects the Cube, drags its Transform, packets travel along a beam to Editor
   B (whose `X` readout visibly trails A's by ~130 ms and catches up), Editor B
   is refused by the ownership lock, then the peer drags the Cube back and
   rotates it. The windows sit in one perspective (`rotateY(±8.5deg)`), the
   scene is drawn with a perspective floor, a studio light, contact shadows, a
   Unity-style gizmo and selection brackets.

2. **Drawn, not shipped.** `site/homepage-hero.js` (no dependencies, no WebGL,
   no fonts, no network) paints both viewports on canvas and drives the
   choreography as a pure function of loop time. `seek()`, a paused frame, the
   first paint and the reduced-motion still all render through one path, so a
   single frame can be inspected and photographed. Off-screen and hidden tabs
   stop the loop.

3. **Install first.** The hero's primary action is now `Get started` →
   `source/` (the real build-from-source path for an early preview), with
   `Try the collaboration` (#demo) and `Explore the docs` beside it. The
   previous primary action moved down a level instead of disappearing.

4. **One theme.** The homepage now follows the same `data-theme` preference as
   the reading pages: a light surface (`#f1f3f5`) with its own tokens, a
   visible theme toggle in the navigation, and browser chrome
   (`theme-color`) that follows the actual theme. The editor windows stay dark
   in both themes — a Unity Editor is a dark application, and the contrast is
   the point. `theme-toggle.js` lost its fixed-home special case.

5. **Motion with a reason, and an off switch.** The hero entrance runs once on
   load (headline rise, then lead/actions/note 60 ms apart, stage settles from
   .985), and the old scroll-reveal script (`homepage-motion.js`, an
   IntersectionObserver fade on every section) was deleted rather than tuned:
   scrolling now moves nothing. The scene is the page's single timed loop and
   carries a real pause button (`aria-pressed`, localized `aria-label`),
   `prefers-reduced-motion` freezes it on the settled frame, and hovering the
   stage tilts the rig by at most 3° for a fine pointer only.

### Copy, translations and pins

Four English strings are new and are translated in all 20 published locale
manifests by hand (drafted, not independently reviewed — the preview locales
stay `noindex`):

| source | role |
| --- | --- |
| `>Get started<` | hero primary action |
| `>Illustration · not Unity<` | stage label (moved above the visual, not a caption under it) |
| `aria-label="Pause the scene"` | pause control |
| `data-play-label="Play the scene"` | play control (swapped by script) |

Everything else the locale manifests anchor is unchanged: all **1,760**
published anchors (1,680 previous + 80 new) resolve in the new source, no
visible text was removed, and `site/index.html` + `site/theme-toggle.js` were
repinned in the 20 manifests after that verification. `site/homepage-motion.js`
was removed from `sharedAssets` and `site/homepage-hero.js` added, so localized
pages load the same script from the published root.

### The design rules this revision follows

Reviewed against `taste-skill` (`design-taste-frontend`, MIT) in
`pickle-skills/skills/taste-skill`:

- hero entrance once, ~1.1 s, `cubic-bezier(.22,1,.36,1)`, transform/opacity only
- **no scroll reveals** — nothing fades or rises as the page scrolls
- hover/press: buttons step 1px up, press sinks 1px and scales .985; no glow sweep
- no caption under any visual: the "not Unity" disclosure is a label above the stage
- scenes/effects only on a technical subject (this is a developer tool), and a
  live scene carries a pause control and a reduced-motion still
- one system: the windows borrow Unity's own vocabulary (Hierarchy, Scene,
  Transform X/Y/Z, gizmo axes) instead of invented UI

### Evidence expected for this revision

- `node --test site/*.test.mjs` (72 tests, including the rewritten
  `homepage-design.test.mjs`), the local Pages build (21 pages,
  `build-agent-web.py`, `verify-agent-site.py`, `verify-site-experience.py`),
  `verify_translation_review_pins.py`, and the repository validators.
- Real browser 1920 / 1440 / 1024 / 768 / 390: no horizontal overflow, the
  hero and its stage inside the first screen at 1440x900 and 1024x900, the two
  windows stacked at 390.
- Mid-drag and lock frames, light and dark themes, Korean and RTL text flow.


## 2026-12-05 (revision 3) — the editor vocabulary below the fold

### What was still wrong

With the live Scene in the hero, the first screen finally looked like the
product. Everything after it did not: the demo was two 92 px grey boxes with
mono labels and a flat square, the workflow and capabilities were the same
ruled table twice, project status was a loose heading, and the page ended on
a heading and a button floating in an empty band. The owner's request for this
pass was simply "make the landing page look good", with real sites and the
design skills as references (Linear, Zed, Tuple and Liveblocks were captured
and compared; `frontend-design`, `taste-skill` and the Web Interface
Guidelines in `pickle-skills` were applied).

### What changed (CSS only; no copy, markup, script or translation change)

1. **Demo panes are small Scene views.** Each fallback pane gets the hero's
   window bar (presence dot, `Editor A`/`Editor B`, the `Cube selected` state on
   the end side), a dark viewport with a perspective floor grid and horizon
   light, an `X` readout row, and a round sync mark between the panes. The cube
   is an inline SVG isometric cube inside Scene-view selection brackets — blue
   normally, amber on Editor B while Editor A holds the lock — with a contact
   shadow. The demo runtime (`editor-demo-v2.js`) is untouched: it still moves
   the element through `--demo-progress`, writes `X`, and keeps its enlarged
   `::after` drag target; dragging still disables the transition.
2. **The workflow is one path.** `Host → Join & verify → Collaborate` become
   numbered stops joined by a line that follows the reading direction
   (`inset-inline-start`), with the last stop lit in the sync colour.
3. **Project status is one contained notice** with the same live dot as the
   hero chip, so the warning reads as a fact about the project.
4. **The page closes on an editor surface.** The contribute block is a dark
   panel in both themes (like the hero windows) with the Scene floor grid
   fading in behind the actions; it sets its own foreground so the light theme
   cannot turn its primary button dark-on-dark. Mask and glow mirror for RTL.
5. **Type and links.** Section headings step up from `clamp(25px,2.7vw,34px)`
   to `clamp(27px,3.1vw,40px)` for a clearer scale under the 52 px headline;
   text links draw their underline in from the reading start; Korean running
   text breaks between words (`keep-all`), as the Korean headline already did.
6. **One scroll-linked moment.** The previous revision's rule was "scrolling
   moves nothing". The owner explicitly asked for the kind of scroll effect
   where content "comes closer" as you scroll, so exactly one element now
   answers scrolling: the recorded Unity capture tilts up from `rotateX(10deg)`
   and scales from .93 to 1 as it enters. It is a CSS scroll timeline
   (`animation-timeline:view()`), gated by `@supports` and
   `prefers-reduced-motion:no-preference`; it animates transform only, so the
   evidence is never hidden or dimmed, and browsers without view timelines get
   the still frame. Per-section reveals stay banned.

### Pins

`site/index.html` changes only in the stylesheet query (`studio2` → `studio3`)
so cached revision-2 CSS cannot survive the deploy. Before the 20 manifests were
repinned, the new source was checked to be byte-identical to the old one apart
from that one string, and all 1,760 published anchors were checked to resolve
the same number of times. No translation changed. `homepage-hero.js` keeps its
`studio2` query because it did not change.

### Evidence expected for this revision

- `node --test site/*.test.mjs` (77 tests; `homepage-design.test.mjs` replaces
  the "scrolling never animates" test with the one-moment contract above and
  adds a below-the-fold vocabulary test), the local Pages build with its
  verifiers, and `verify_translation_review_pins.py`.
- Real browser: 1440 light and dark, 390 dark, 1024 Korean dark, 1440 Arabic
  (RTL); demo moved and locked states; the capture mid-approach and settled;
  no horizontal overflow at any of those widths.

## 2026-12-05 (revision 4) — take over the hero

This follow-up starts from the published revision-3 draft. The hero retains its
illustration label and autoplay choreography, with direct Cube movement on the
stage plus a native range input for keyboards. Moving the object pauses the
choreography and updates both illustrated X readouts; Play returns control to
the scene. The collaboration illustration is not actual Unity.

The actual Unity evidence video keeps its landscape original, controls, and
no-script fallback. At narrow widths it uses a square reframe of the same
398-frame recording, with both Editors still present. The muted recording loops
when the reader reaches it; native pause and reduced-motion preference take
precedence. The cube mark and two collaborator colors are independent of the
site-wide link and focus colors.

The two new control strings are translated in the existing 20 homepage locale
manifests. No locale lifecycle, shared navigation, or product scope changed.

## 2026-12-05 (revision 5) — display type from the reviewed prototype

The owner reviewed a bolder, English-only private prototype of the landing page
and asked for a partial port. Revision 4 already brought over its hero
takeover, phone capture and Cube mark; the one piece still missing was its
type. This revision changes presentation only: no English copy, DOM ID or
translation anchor changed, and `site/index.html` differs only in the
stylesheet cache key, so the locale manifests were re-pinned after the build
re-verified every anchor.

- **Archivo** (SIL OFL 1.1, `site/assets/fonts/OFL.txt`) sets the headline,
  section headings and brand. It is self-hosted, instanced at width 112 and
  weights 560–780, and split by `unicode-range` into Latin (~31 KB, the only
  file an English page loads), Latin Extended and Vietnamese. No font CDN.
- Sizes are revision 4's; only family, weight and tracking moved, since the
  wide face needs less negative tracking.
- Locales whose script Archivo does not draw (ko, ja, zh, ru, uk, ar) keep
  headings in the system face, so one headline never mixes two faces. The
  brand stays Archivo everywhere.

### Handoff: prototype copy that needs translation

These were part of the prototype but change English copy, so they need all
twenty locales reviewed with them (`reviewedSources`, `reviewedEnglishUi`).
They are proposals, not implemented:

1. **Headline:** "Edit one Unity Scene together." The build pipeline rewrites
   the built headline for search intent, so change it there and in
   `site/index.html` together.
2. **Capability status board** in place of the four-item list in `#features`:
   one row per area with a status chip — Presence and selection (*Works*);
   Transform sync, Locking and ownership, Same-Scene Hierarchy, Joining a
   project (*Stabilizing*); Prefabs and other assets, Internet without setup
   (*Not yet*) — ending with "Release status: field testing is not finished."
   Re-derive every row from `docs/STATUS.md` when implementing.
3. ~~**A visible "Server" node** on the hero's sync beam~~ — withdrawn in
   revision 6, which removed the drawn beam.

### Verification (revision 5)

- `node --test site/homepage-design.test.mjs`, with the h1/h2 pins moved to the
  display face and a new check for the self-hosted face, its licence and the
  non-Latin heading rule.
- Local Pages build and its verifiers; translation review pins.
- Real browser: English, German, Korean, Russian and Arabic at desktop and
  phone widths; no console errors, failed requests or horizontal overflow.

## 2026-12-05 (revision 6) — one demonstration, one site

### What the owner reported

Three problems, with screenshots of the Korean homepage and the Korean
how-it-works, status and docs pages:

1. **Duplicated.** The homepage told the same story — two Editors sharing one
   Cube — four times: the canvas illustration in the hero, the 2D demo in
   `#demo`, the three.js demo behind its "Open the 3D illustration" button,
   and the recorded Unity capture in `#proof`.
2. **The 2D demo looked cheap.** It was the default view of `#demo`.
3. **Not one site.** The reading pages still used the earlier neon-lime layer
   (Barlow Condensed in upper case, mono letter-spaced navigation, a Google
   Fonts import), while the homepage was graphite and steel blue.

The owner chose to keep the video only and to bring the reading pages to the
homepage's design.

### What changed

- **The capture is the hero.** `#demo` is now the `<figure>` under the
  headline: the recorded Unity footage in a dark editor frame with an
  "Actual Unity capture" bar, and the evidence boundary ("Recorded development
  evidence; not a production-readiness claim") in its caption. The canvas
  illustration, the 2D fallback and the 3D loader are gone from the page, and
  so are the "Try the collaboration" button and the `#proof` section. The
  remaining sections are numbered 01 and 02.
- **Playback** moved unchanged from `homepage-hero.js` (deleted) into
  `site/homepage-capture.js`: native controls, the square cut on phones, and
  play only while on screen — never after the reader pauses, in a hidden tab,
  or with reduced motion. `site/homepage-capture.test.mjs` runs the same
  scenarios against the new file.
- **One palette, one type, one mark.** `site/site-theme.css` now holds the
  graphite tokens, the Archivo `@font-face` rules, the `--display` token with
  its non-Latin rule, and the cube mark, for the homepage and the reading pages
  alike. `site/reading-design.css` was rewritten to the homepage's navigation,
  width (1120 px), pill label, sentence-case Archivo headings, panels and
  radii. No web-font service remains. `theme-toggle.js` gives the browser
  chrome the same colour on every page.

### What did not change

- No new English copy. Every string in the new hero already had reviewed
  translations; the rules for removed copy were deleted from the twenty
  manifests, "02 / " was dropped from the capture label and the two remaining
  section numbers moved down, mechanically, in every locale.
- `editor-demo-v2.js`, `editor-demo-v4.js`, `editor-demo-localize.js`, their
  translations and the translation-packet pipeline that produces them are
  still in the repository, unused by the page. Retiring them touches the
  translation tooling and its workflow, so it is a separate change.
  *Follow-up:* that change has since removed the demo files, their twenty
  runtime bundles and the packet's editor-demo target; the homepage path of
  the translation packet remains.

### Pins

`site/index.html` and `site/theme-toggle.js` changed, so all twenty manifests
were re-pinned after the build re-verified every remaining anchor. The
`theme-toggle.js` change is the chrome colour only; its translated labels are
unchanged. The build's required structural ids no longer list the removed
demo controls or `#proof`; `#demo`, `#main` and `#status` remain required.

### Verification (revision 6)

- `node --test site/*.test.mjs`, with tests for the capture hero, the absence
  of the removed demo, the shared palette/type/mark and the reading pages'
  design rules; the canvas runtime tests went with the runtime.
- Local Pages build and its verifiers.
- Real browser: English, Korean and Arabic homepages and the Korean
  how-it-works, status and docs pages, at desktop and phone widths, dark and
  light; no console errors or horizontal overflow.
