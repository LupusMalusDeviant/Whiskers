# Services / Help

Supplies the content for the in-app **Hilfe** page (`/help`), a complete user handbook.

| File | Purpose |
|---|---|
| `IHelpContentService.cs` / `HelpContentService.cs` | Returns the ordered list of handbook **chapters**. Content is static: Markdown prose plus a few hand-drawn, theme-aware **SVG diagrams**, **screenshots** from `wwwroot/help/` and **screenshot placeholders** for UI-heavy chapters. No external state. |

The data model lives in [`../../Models/Help/HelpModels.cs`](../../Models/Help/HelpModels.cs)
(`HelpChapter` > `HelpSection` > optional `HelpFigure`). The page
[`../../Components/Pages/Help.razor`](../../Components/Pages/Help.razor) renders chapters with a
searchable table of contents, turns each section's Markdown into HTML via **Markdig**, and draws
SVG figures inline, shows a screenshot, or a placeholder box where one can be dropped in later.

**To extend the handbook:** add a `HelpChapter` to the list in `HelpContentService`. Use
`Shot("caption")` for a screenshot placeholder, `Img("caption", "/help/file.png")` for a screenshot or
`Diagram("caption", svg)` for an inline SVG. Screenshots ship with every installation: demo data only,
captured as described in [`docs/product/screenshots.md`](../../../../docs/product/screenshots.md#in-app-help-images).
SVG diagrams should use the theme CSS variables (`var(--sw-accent-primary)`, `var(--sw-text-primary)`
...) so they track the active theme. Registered interface-first in `Program.cs`.
