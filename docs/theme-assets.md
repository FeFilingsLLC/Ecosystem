# Theme assets — the contract

The console's themes used to be pure CSS: gradients, repeating-linear-gradients and a couple of
emoji ornaments. Each theme now also wears **three generated textures**, which is what makes it
read as a material instead of as a colour scheme.

This file is the contract between the people who *make* the textures and the stylesheet that
*consumes* them. Both sides can work at once only because the names below are fixed.

## 1. Where the files go

```
src/ES.Central.Ui/wwwroot/themes/<theme-id>/body.webp    the page background
src/ES.Central.Ui/wwwroot/themes/<theme-id>/panel.webp   panels, cards, sidebar, table headers
src/ES.Central.Ui/wwwroot/themes/<theme-id>/btn.webp     buttons and the brand mark
```

`<theme-id>` is the same id as `ThemeState.Themes` and `html[data-theme="…"]` — `steel`, `light`,
`masonry`, …

The stylesheet lives at `wwwroot/css/site.css`, so it reaches these with a **relative** url:
`url("../themes/steel/body.webp")`. It must stay relative: the same stylesheet is served from the
web console as `_content/ES.Central.Ui/css/site.css` and from the MAUI app out of the same
`wwwroot`, and an absolute path would resolve against the host root and 404 in one of them.

## 2. Shape of one file

| | |
|---|---|
| format | WebP (lossy), RGB, no alpha |
| size | 512 × 512, square |
| budget | ≤ 90 KB |
| content | the material ONLY — no text, no border, no vignette, no props |

No border or vignette is baked into the file, because the stylesheet decides whether a panel is
inset, bevelled or flush; a texture that already has a border fights it.

`/tmp/theme_assets.py <generated-image> <dest.webp> [pixel]` produces exactly this from a
1024 × 1024 generation: it centre-crops to square, resizes to 512, and steps WebP quality down
until the file fits the budget. Pass `pixel` for pixel-art themes so hard pixel edges survive.

Generations land in `~/repos/generated-images/` under a timestamp name — that name says nothing
about the theme, so the mapping is recorded in §5 below and each theme's files are copied to their
real names immediately.

## 3. How the stylesheet reads them

Every image is behind a variable that already exists or is added by this refactor. A theme sets
the variable; the component never knows which theme is on — the rule the stylesheet has always
followed.

```css
--body-bg-image     /* layered under an optional tint gradient, per theme */
--body-bg-size
--panel-bg-image    /* panel, .card, sidebar, inputs */
--panel-bg-size
--sidebar-bg-image
--sidebar-bg-size
--btn-bg-image      /* laid OVER --btn-bg, which stays the gradient fallback */
--btn-bg-size
--brand-bg-image
```

⚠️ **A missing asset must not break a theme.** The `:root` defaults stay `none`, and a theme whose
image is absent still renders its gradient. That is what keeps the stylesheet honest in a host that
has not copied `wwwroot` (and it is why the tests can read the CSS without the binaries).

## 4. The three new themes

Their palettes are fixed here so the textures and the CSS agree about warmth and contrast.

| | Masonry | Cartoon | Christmas |
|---|---|---|---|
| body | rough dry-stone wall, warm grey limestone, deep mortar shadows | flat cream paper, faint halftone dots | deep pine green, snow-dusted evergreen |
| panel | dressed stone block, chiselled face | white card, no texture (flat) | knitted wool / plaid, snowy edge |
| button | carved sandstone, tool marks | bright red enamel, thick black outline | glossy red lacquer with a gold sheen |
| bg / panel | `#38352f` / `#47433a` | `#f7f3e8` / `#ffffff` | `#0e2a1c` / `#143524` |
| border | `#211f1b` | `#101010` (3px) | `#0a1f14` |
| text / accent | `#f0e9dc` / `#c98a3c` | `#141414` / `#ff3b3b` | `#eaf3ea` / `#d62828` |

Masonry is stone, **not** marble: `marble` is pale polished stone with thin veins and teal ink, so
masonry is matte, warm grey, chunky and mortared. Cartoon is flat and outlined — it must not be
soft-shaded. Christmas carries green/red/gold and a cold blue-white snow highlight.

## 5. Source of the shipped tiles

This table covers all 18 themes. Nine existing themes were generated before this refactor and are
already on disk; they are copied to their real names rather than generated again. The other nine were
generated for this branch. The `dos` and `minecraft` tiles were normalised with `pixel`
(nearest-neighbour), as described in §2.

| theme | body | panel | btn |
|---|---|---|---|
| dark | `generated-20261227-215858` | `generated-20261227-215903` | `generated-20261227-215907` |
| light | `generated-20261227-215917` | `generated-20261227-215912` | `generated-20261227-215920` |
| steel | `generated-20261227-215430` | `generated-20261227-215928` | `generated-20261227-215932` |
| wood | `generated-20261227-215945` | `generated-20261227-215952` | `generated-20261227-215956` |
| marble | `generated-20261227-220003` | `generated-20261227-220007` | `generated-20261227-220011` |
| minecraft | `generated-20261227-220018` | `generated-20261227-220024` | `generated-20261227-220030` |
| cyberpunk | `generated-20261227-220041` | `generated-20261227-220038` | `generated-20261227-220047` |
| forest | `generated-20261227-220100` | `generated-20261227-220056` | `generated-20261227-220105` |
| steampunk | `generated-20261227-220116` | `generated-20261227-220123` | `generated-20261227-220126` |
| kawaii | `generated-20261227-222214` | `generated-20261227-222219` | `generated-20261227-222227` |
| christmas | `generated-20261227-222241` | `generated-20261227-222253` | `generated-20261227-222302` |
| alien | `generated-20261227-222711` | `generated-20261227-222717` | `generated-20261227-222724` |
| space | `generated-20261227-222729` | `generated-20261227-222739` | `generated-20261227-222744` |
| cobalt | `generated-20261227-222806` | `generated-20261227-222810` | `generated-20261227-222813` |
| xp | `generated-20261227-222820` | `generated-20261227-222825` | `generated-20261227-222828` |
| dos | `generated-20261227-222837` | `generated-20261227-222841` | `generated-20261227-222845` |
| masonry | `generated-20261227-222925` | `generated-20261227-222935` | `generated-20261227-222942` |
| cartoon | `generated-20261227-222949` | `generated-20261227-222957` | `generated-20261227-223007` |

## 6. What a texture must NOT be

- **Not a picture.** No objects, no scenes, no icons, no lettering. A generated `cartoon` background
  that arrives with a speech bubble in it is unusable: the page draws its own content on top.
- **Not high contrast in the wrong place.** Body textures sit under body text, so they stay inside
  a narrow band of luminance; the contrast is delivered by the tint gradient the theme lays over
  them, not by the texture.
- **Not a pattern with an obvious seam.** The panel texture tiles, so a visible seam repeats down
  the page. Ask for "seamless tileable".
