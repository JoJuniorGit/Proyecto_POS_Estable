---
name: web-pos-patterns
description: >-
  Router for the React 19 + Vite web client. Design rules are not duplicated here: read DESIGN.md
  for tokens, typography, pills and components, and PRODUCT.md for product truth and the POS
  hotkey map. Activate when editing Web.Frontend components, styles, checkout modals or POS
  interactions; load those two files before writing.
---

# Web client — source pointers

This skill no longer owns design rules. The old token block (blue `--primary`, radii 10/16), the
pill geometry/palette and the hotkey table were removed so they cannot conflict with the canonical
sources. Do not reintroduce them.

## Read before editing web UI

1. `DESIGN.md` — visual system: colors, typography, layout, shapes, components, pills, dark rules.
2. `PRODUCT.md` — product truth, operating context and the POS hotkey map.
3. `Web.Frontend/src/styles/tokens.css` — the CSS custom properties actually implemented.
   Tokens `--radius-md: 10px` and `--radius-lg: 16px` are legacy; new surfaces use the scale in
   `DESIGN.md`.

## Implementation patterns

No code snippets are duplicated here. Use the real modules:

- POS hotkeys and gating: `Web.Frontend/src/hooks/usePosHotkeys.js`.
- Money parsing and formatting: `Web.Frontend/src/utils/formatters.js`.

If code and documentation disagree, the code is observed behavior and `DESIGN.md` is the intended
system. Report the drift instead of inventing a third rule.
