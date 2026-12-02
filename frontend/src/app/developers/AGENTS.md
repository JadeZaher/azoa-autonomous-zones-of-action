# /developers — public developer docs

Six public pages (readable signed out), in reading order: Quickstart (`page.tsx`), `concepts`, `rules`, `templates`, `harness`, `api`. `pages.ts` is the single list: path, nav label, SEO title and description, and the one next action shown at the foot of each page. `content/public-documents.ts` registers the same list, so the sitemap, canonical URLs and the public-HTML rules (no API origin injected) follow from it.

## §generated-data

`_generated/` is written by `node scripts/build-devkit.mjs` (see `devkit/AGENTS.md` §single-source); never edit it.

| File | Source | Used by |
| ---- | ------ | ------- |
| `rules.json` | `components/action-builder/workflow-rules.json` plus `devkit/rule-fixes.json` | Rules page |
| `templates.json` | `devkit/generated/templates.json` (exported from `WorkflowTemplateCatalog`), without the create bodies | Templates page |
| `prompts.json` | `devkit/plugin/prompts/*.md` | Harness page |

`_components/generated-tables.tsx` renders them; counts on the pages come from the data, never from hand-typed numbers. `developers.test.tsx` checks the rendered pages against the builder's rules file and the catalogue export.

## §conventions

- Pages reuse `LegalDocument` / `LegalSection` (the public landing chrome); `_components/docs-page.tsx` adds the page switcher and the next action. No new dependencies; there is no MDX here.
- The network banner comes from the root layout (`NodePostureProvider`), so these pages keep it without doing anything.
- Links to app routes (`/developer-access`, `/api-keys`) are plain `<a>` full navigations, like the landing nav: public HTML carries no API origin, so the app route must load fresh.
- Do not import values from `components/landing/chrome` into these server pages: that module is `'use client'`, so a constant imported from it is a client reference on the server.
- Copy rules: plain words, no blockchain vocabulary beyond the product's own, one next action per page, and state the engine limits wherever a page could imply otherwise.
