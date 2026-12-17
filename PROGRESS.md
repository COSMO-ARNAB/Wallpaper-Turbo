# Website progress

## 2026-12-15
Redesigned homepage and navigation, replaced release snapshots with GitHub links, fixed legal metadata and prefetch errors, removed motion and added original sunset artwork. No downloaded wallpapers included.
npm ci, production export, graphify update and Edge checks passed at 360, 390, 768 and 1366 px under /Wallpaper-Turbo/. No overflow or missing anchors. Local CLS below 0.003. Live deployment and field performance verification pending.

## 2026-12-16
Added Free forever and Open source to the hero, download area and metadata. Verified the GPL v3 link returned 200. Production build, graph update and Edge checks passed for both messages and viewport fit at 320, 390, 768, 1024 and 1440 px. Pages run 49797214919 passed. Edge verified both open source links and sunset artwork on the public homepage.

## 2026-12-16 · Automatic release label
The homepage checks GitHub latest once per load and falls back to a release link. Production build and graph update passed. Edge at 320 px passed simulated v2.0.0, v3.1.0, HTTP 403 and blank tag cases with both installer URLs intact. Pages run 49798640380 succeeded. Edge confirmed the production API returned 200 and the hero showed Latest release v2.0.0.

## 2026-12-16 · Installer download counter
Added a per-visit total for both published installer filenames across release pages. Build, graph update and Edge checks passed for pagination, ignored manifests, 320/1440 px layouts and second-page failure. GitHub CLI reported 581 downloads across 22 installers. Pages run 49801658868 passed. Edge showed 581 installer downloads alongside v2.0.0 on the public site.

## 2026-12-16 · Animated dashboard preview
Replaced the hero image with an eight-second muted demo using original artwork and simulated wallpaper switching. Added poster, native controls and reduced-motion handling. Build and graph update passed. Edge verified playback at 1440 and 390 px, looping at 1440 px, and reduced-motion manual playback at 320 px. Pages run 49806472132 passed. The same playback and layout checks passed on the public site.

## 2026-12-16 · Responsive homepage refinements
Aligned the release and download stats, improved tablet and phone layouts, tightened spacing, added feature icons, Windows setup instructions and branded support links. Build and graph refresh passed. Edge checked ten widths from 320 to 1440 px, the guide, anchors and both installer links. GitHub Issues returned 200. Pages run 49808746115 passed. Live Edge checks confirmed all ten layouts, guide, stats, video looping and reduced-motion playback.

## 2026-12-16 · Demo and setup refinements
Added an expandable keyboard-accessible demo, ambient hero lighting and four interactive feature illustrations. Replaced the closed setup disclosure with visible instructions and FAQs. Unified mobile headlines, legal headers and footer spacing. Production build, graph update and Edge checks passed across 17 widths and all four feature states, including modal playback, Escape/focus return, reduced motion, footer navigation, FAQs and legal pages. Pages run 49810886433 passed. The same Edge checks passed on the public site with no page errors or failed HTTP responses.

## 2026-12-17 · Cinematic import and interactive wallpaper previews
Replaced the 8-second dashboard loop with a 15.5-second staged import demo using the WPF dashboard, updated confirmation dialog and original scenery. Added phone fullscreen and copy-link fallbacks, visibility-aware playback, a keyboard-accessible comparison slider and game, GPU and offline simulations. Corrected format claims against the v2.0.0 importer and clarified site requests to GitHub.

Production build, graph refresh, diff checks and Playwright Edge tests passed. Verified 15 viewport widths, desktop and emulated mobile playback, simulated backgrounding, reduced motion, blocked clipboard/fullscreen, manual pause and video/GIF switching. Fixed the source-change playback regression found during testing. Pages run 50005976949 and public browser checks passed. Live stats showed v2.0.0 and 584 installer downloads. Physical iOS and Android devices remain untested. GitHub reported a Node 20 deprecation warning for existing Actions.

## 2026-12-17 · Folded W branding
Used the current app artwork in the header, footer, legal pages, favicon, web app manifest and touch icons. Re-rendered the dashboard, file picker and taskbar in the import video and refreshed its poster and social image. Versioned the icon and media URLs for returning visitors. Production build, Chrome asset checks, Edge browser tests, diff check and graph update passed. Inspected all three logo placements and decoded all 465 frames. Pages deployment 50007656169 and live Chrome checks passed. Live assets matched the export after accounting for Git line endings in the SVG.
