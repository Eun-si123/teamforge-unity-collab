# TeamForge — landing page design notes

Two design revisions are recorded here:

- **2026-11-23** — comic-poster hero, then a progressively simplified two-editor hero after desktop and mobile corrections.
- **2026-12-05** — the current "editor surface" redesign, which replaces that poster treatment (see the last section).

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
