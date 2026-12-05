# @dream-agent-kit/tokens

Design tokens as CSS custom properties, one keyboard focus ring and a reduced-motion contract, with their JS half. The
values are neutral greys with one blue accent, in a light and a dark theme: a product's palette stays in the product and
overrides them. No dependencies.

```bash
npm install @dream-agent-kit/tokens
```

```js
import '@dream-agent-kit/tokens/tokens.css'; // first: the roles and their neutral defaults
import './styles/palette.css';                // the product's own values for the same names
import '@dream-agent-kit/tokens/focus.css';  // the ring
import './styles/app.css';
import '@dream-agent-kit/tokens/motion.css'; // last
```

## The contract

- **Names.** The colour roles Echo of Dreams' `theme-variables.css` and Relay's PWA tokens already use, their union:
  `--color-bg-primary`, `-bg-secondary`, `-bg-elevated`, `--color-surface-default`, `-hover`, `-sunken`, `-raised`,
  `--color-border-default`, `-strong`, `--color-text-primary`, `-secondary`, `-tertiary`, `-on-primary`,
  `--color-primary-main`, `-hover`, `-tint`, `--color-link`, `--color-inverse-bg`, `-text`, `--color-warning-bg`,
  `-border`, `-text`, `--color-focus`, `--color-overlay`, `--color-effects-shadow`. Plus `--font-ui`, `--font-mono`,
  `--focus-ring-width`, `--focus-ring-offset`, `--duration-fast`, `-default`, `-slow` and `--easing-out`.
  `TOKEN_NAMES` and `COLOR_ROLES` export the list.
- **Themes.** Light on `:root`, dark on `:root[data-theme='dark']`, which the product sets before first paint. Both
  blocks sit in the cascade layer `agentkit-tokens` (and are `:where(...)` inside it). A product's palette wins when it
  is unlayered, whatever the import order, or in a layer declared after `agentkit-tokens`: import `tokens.css` first,
  or state the order up front with `@layer agentkit-tokens, <yours>;`. A product that overrides the palette overrides
  both themes.
- **Contrast.** `contrastPairs` is what every theme of these roles promises: text 4.5 : 1 on every read ground, the
  focus ring and a strong edge 3 : 1 on every ground they touch. The defaults pass (this package's tests run
  @dream-agent-kit/tooling's check), and a product runs the same pairs over its own palette:
  `checkContrast(readThemes(css, themes), contrastPairs)`.
- **Focus ring.** `focus.css`: `:focus-visible` draws `var(--color-focus)` at `--focus-ring-width` (2px) and
  `--focus-ring-offset` (2px); a mouse or touch focus draws none. `focusRing` is the same ring as a style object, for a
  surface that stands in for a hidden control.
- **Reduced motion.** `motion.css`: under `prefers-reduced-motion: reduce` or `:root[data-reduced-motion='reduce']`,
  animations and transitions collapse to 0.01ms and one iteration (so `animationend` still fires and nothing is left
  hidden) and smooth scrolling stops. Reduction only ever adds; there is no value that allows motion back. The two blocks
  carry the same declarations, and the tests hold them to it.
- **The JS half**, for what CSS can't reach (a JS timer paced to an animation, `scrollIntoView({ behavior })`,
  `element.animate()`): `prefersReducedMotion()`, `storedReducedMotion()`, `setReducedMotionPreference('reduce' |
  'system' | null)`, `subscribeReducedMotion(onChange)` (the media query and the attribute both), `motionSafeDuration(ms)`,
  `motionSafeTransition(t)`, `duration`. Also `defaults` (the CSS values as data, per theme) and `cssVar(name, fallback)`.

## Moving over

**Echo of Dreams**
- `shared/styles/theme-variables.css` (Midnight) stays: it is EoD's palette, and it overrides these names. The roles
  only Relay uses (`--color-surface-sunken`, `-raised`, `--color-border-strong`, `--color-text-on-primary`,
  `--color-primary-hover`, `-tint`, `--color-inverse-*`, `--color-warning-*`, `--color-overlay`) have no Midnight value,
  so with `tokens.css` imported they resolve to the neutral light defaults: give them Midnight values before a component
  reads one, or import only `focus.css` and `motion.css` until then.
- `shared/ui/src/css/focus.css` → `@dream-agent-kit/tokens/focus.css` (the same rule; width and offset are now tokens
  with 2px as their fallback).
- `shared/ui/src/css/motion.css` → `@dream-agent-kit/tokens/motion.css`. EoD keeps its `.dui-marquee` rule in its own
  sheet, in both blocks.
- `shared/ui/src/tokens/transitions.ts`: `prefersReducedMotion`, `storedReducedMotion`, `setReducedMotionPreference`,
  `subscribeReducedMotion`, `motionSafeTransition`, `motionSafeDuration` and `REDUCED_MOTION_ATTRIBUTE` come from the
  package. EoD keeps `useReducedMotion`, the appearance runtime's `reducedMotionSettled` state and its `transitions`
  strings. `focusRing.primary` (commonStyles) can spread `focusRing`.

**Relay**
- `pwa/src/styles/tokens.css` keeps its values (and the `--pal-*` palette, the sizes and the fonts, which are Relay's):
  import the package's `tokens.css` before it.
- `pwa/src/styles/focus.css` and `motion.css` → the package's (the same rules).
- `screens/Features.tsx`'s inline check → `prefersReducedMotion()`; `state/prefs.ts` writing `dataset.reducedMotion` →
  `setReducedMotionPreference`.
