using System.Text;
using System.Text.Encodings.Web;

namespace SilentScan.Core.Reporting;

internal static class RuleDocStyle
{
    public static void AppendHead(StringBuilder sb, string title, string description, string root)
    {
        sb.Append("""
            <!DOCTYPE html>
            <html lang="en">
            <head>
            <meta charset="UTF-8">
            <meta name="viewport" content="width=device-width, initial-scale=1.0">
            <title>
            """);
        sb.Append(HtmlEncoder.Default.Encode(title)).Append("</title>\n");
        sb.Append("<meta name=\"description\" content=\"").Append(HtmlEncoder.Default.Encode(description)).Append("\">\n");
        sb.Append("<link rel=\"icon\" href=\"").Append(root).Append("favicon.svg\" type=\"image/svg+xml\">\n");
        sb.Append("<link rel=\"apple-touch-icon\" href=\"").Append(root).Append("apple-touch-icon.png\">\n");
        sb.Append("""
            <meta name="theme-color" content="#08090c" media="(prefers-color-scheme: dark)">
            <meta name="theme-color" content="#fbfbfd" media="(prefers-color-scheme: light)">
            <link rel="preconnect" href="https://fonts.googleapis.com">
            <link rel="preconnect" href="https://fonts.gstatic.com" crossorigin>
            <link href="https://fonts.googleapis.com/css2?family=IBM+Plex+Mono:wght@400;500&family=Instrument+Sans:wght@400;500;600;700&display=swap" rel="stylesheet">
            <style>

            """);
        sb.Append(Css).Append("\n</style>\n</head>\n<body>\n");
    }

    public static void AppendTopBar(StringBuilder sb, string root, bool onCatalog)
    {
        sb.Append("<a class=\"skip\" href=\"#main\">Skip to content</a>\n");
        sb.Append("<header class=\"topbar\">\n  <nav class=\"topbar-inner\" aria-label=\"Site\">\n");
        sb.Append("    <a class=\"brand\" href=\"").Append(root).Append("index.html\" aria-label=\"MsSQL SilentScan\"><svg class=\"mark\" viewBox=\"0 2 48 36\" aria-hidden=\"true\" focusable=\"false\"><defs><linearGradient id=\"brand-g\" x1=\"0\" y1=\"0\" x2=\"0\" y2=\"1\"><stop offset=\"0\" stop-color=\"#4d9bff\"/><stop offset=\"1\" stop-color=\"#1668e3\"/></linearGradient></defs><path d=\"M7 8C7 5.2 14.6 3 24 3s17 2.2 17 5v24c0 2.8-7.6 5-17 5S7 34.8 7 32z\" fill=\"url(#brand-g)\"/><ellipse cx=\"24\" cy=\"8\" rx=\"17\" ry=\"5\" fill=\"#7db6ff\"/><text x=\"24\" y=\"33\" text-anchor=\"middle\" font-family=\"IBM Plex Mono, ui-monospace, SFMono-Regular, Menlo, Consolas, monospace\" font-size=\"10\" font-weight=\"700\" letter-spacing=\"-0.4\" fill=\"#ffffff\">MsSQL</text><path class=\"halo\" d=\"M1.5 17H17L19.8 11.5L24 22L26.8 17H46.5\"/><path class=\"blip\" d=\"M1.5 17H17L19.8 11.5L24 22L26.8 17H46.5\"/></svg>silentscan</a>\n");
        sb.Append("    <a class=\"navlink\" href=\"").Append(root).Append("rules.html\"").Append(onCatalog ? " aria-current=\"page\"" : string.Empty).Append(">Rules</a>\n");
        sb.Append("    <a class=\"navlink\" href=\"").Append(RuleDocSite.SourceUrl).Append("\">GitHub</a>\n");
        sb.Append("  </nav>\n</header>\n");
    }

    public const string Css = """
        :root {
          color-scheme: dark light;
          --void: #08090c;
          --sunken: #050609;
          --pane: #101217;
          --well: rgba(255, 255, 255, 0.03);
          --edge: rgba(255, 255, 255, 0.1);
          --edge-soft: rgba(255, 255, 255, 0.065);
          --fg: #f3f5f8;
          --dim: #a3adba;
          --faint: #8590a0;
          --signal: #4d9bff;
          --signal-lo: #1668e3;
          --signal-hi: #4d9bff;
          --signal-bg: rgba(77, 155, 255, 0.12);
          --signal-line: rgba(77, 155, 255, 0.34);
          --alert: #ff6152;
          --alert-bg: rgba(255, 97, 82, 0.07);
          --alert-line: rgba(255, 97, 82, 0.32);
          --ok: #4cc38a;
          --ok-bg: rgba(76, 195, 138, 0.07);
          --ok-line: rgba(76, 195, 138, 0.32);
          --display: "Instrument Sans", "Helvetica Neue", Arial, sans-serif;
          --body: "Instrument Sans", -apple-system, BlinkMacSystemFont, "Segoe UI", Helvetica, Arial, sans-serif;
          --mono: "IBM Plex Mono", ui-monospace, SFMono-Regular, Menlo, Consolas, monospace;
        }
        @media (prefers-color-scheme: light) {
          :root {
            --void: #fbfbfd;
            --sunken: #f2f3f7;
            --pane: #ffffff;
            --well: rgba(15, 20, 30, 0.035);
            --edge: rgba(15, 20, 30, 0.12);
            --edge-soft: rgba(15, 20, 30, 0.08);
            --fg: #0a0c11;
            --dim: #4e5765;
            --faint: #626b7a;
            --signal: #0969da;
            --signal-lo: #1d5fd0;
            --signal-hi: #3b82f6;
            --signal-bg: rgba(9, 105, 218, 0.075);
            --signal-line: rgba(9, 105, 218, 0.26);
            --alert: #c0341d;
            --alert-bg: #fff6f4;
            --alert-line: #ecbdb4;
            --ok: #1a7f45;
            --ok-bg: #f3fbf6;
            --ok-line: #a9d9bb;
          }
        }
        * { box-sizing: border-box; }
        [hidden] { display: none !important; }
        [id] { scroll-margin-top: 4.75rem; }
        html { -webkit-text-size-adjust: 100%; }
        body {
          margin: 0;
          background: var(--void);
          color: var(--fg);
          font-family: var(--body);
          font-size: 1rem;
          line-height: 1.62;
          -webkit-font-smoothing: antialiased;
        }
        a { color: var(--signal); text-decoration: none; }
        a:hover { text-decoration: underline; text-underline-offset: 3px; }
        a:focus-visible, input:focus-visible { outline: 2px solid var(--signal); outline-offset: 3px; }
        .skip {
          position: absolute;
          left: 1rem;
          top: -4rem;
          z-index: 30;
          padding: 0.55rem 0.9rem;
          border-radius: 10px;
          background: var(--pane);
          color: var(--fg);
          border: 1px solid var(--edge);
        }
        .skip:focus { top: 0.75rem; }
        .topbar {
          position: sticky;
          top: 0;
          z-index: 20;
          background: color-mix(in srgb, var(--void) 84%, transparent);
          backdrop-filter: blur(16px) saturate(1.2);
          border-bottom: 1px solid var(--edge-soft);
        }
        .topbar-inner {
          max-width: 1040px;
          margin: 0 auto;
          padding: 0 1rem;
          height: 56px;
          display: flex;
          align-items: center;
          gap: 1.3rem;
        }
        .brand {
          font-family: var(--mono);
          font-weight: 500;
          font-size: 0.95rem;
          letter-spacing: -0.03em;
          color: var(--fg);
          display: flex;
          align-items: center;
          gap: 0.55rem;
          margin-right: auto;
        }
        .brand:hover { text-decoration: none; }
        .brand .mark { width: 44px; height: 33px; flex: none; overflow: visible; filter: drop-shadow(0 0 10px var(--signal-line)); }
        .brand .mark path.halo, .brand .mark path.blip { fill: none; stroke-linecap: round; stroke-linejoin: round; }
        .brand .mark path.halo { stroke: var(--void); stroke-width: 3.6; }
        .brand .mark path.blip { stroke: var(--alert); stroke-width: 1.8; }
        .navlink { color: var(--dim); font-size: 0.9rem; font-weight: 500; }
        .navlink:hover, .navlink[aria-current="page"] { color: var(--fg); text-decoration: none; }
        main {
          max-width: 860px;
          margin: 0 auto;
          padding: 2.6rem 1rem 5rem;
          overflow-wrap: break-word;
        }
        main.catalog { max-width: 1040px; }
        h1, h2, h3 { font-family: var(--display); text-wrap: balance; }
        h1 {
          font-size: clamp(2rem, 5.4vw, 2.9rem);
          font-weight: 700;
          line-height: 1.05;
          letter-spacing: -0.035em;
          margin: 0 0 0.6rem;
        }
        h2 {
          font-size: 1.4rem;
          font-weight: 700;
          letter-spacing: -0.025em;
          line-height: 1.2;
          margin: 2.6rem 0 0.8rem;
          padding-bottom: 0.5rem;
          border-bottom: 1px solid var(--edge-soft);
        }
        h3 { font-size: 1.08rem; font-weight: 600; letter-spacing: -0.015em; margin: 1.8rem 0 0.5rem; }
        p { margin: 0.5rem 0; text-wrap: pretty; }
        .tagline { color: var(--dim); font-size: 1.05rem; margin: 0 0 2rem; max-width: 70ch; }
        .crumbs { font-family: var(--mono); font-size: 0.8rem; color: var(--faint); margin: 0 0 1.4rem; }
        .crumbs a { color: var(--dim); }
        .crumbs .sep { margin: 0 0.45rem; }
        code, pre { font-family: var(--mono); }
        code {
          background: var(--well);
          border: 1px solid var(--edge-soft);
          border-radius: 5px;
          padding: 0.08em 0.35em;
          font-size: 0.88em;
        }
        pre {
          background: var(--sunken);
          border: 1px solid var(--edge-soft);
          border-radius: 12px;
          padding: 0.95rem 1.05rem;
          overflow-x: auto;
          font-size: 0.85rem;
          line-height: 1.6;
          margin: 0.5rem 0;
        }
        pre code { background: none; border: 0; padding: 0; font-size: inherit; }
        .rationale { margin: 0.6rem 0; }
        .fix { margin: 0.6rem 0; padding-left: 1rem; border-left: 3px solid var(--signal); }
        .example { margin: 0.5rem 0; font-size: 0.92em; color: var(--dim); }
        .example-path { font-size: 0.8em; color: var(--faint); margin: 1rem 0 0.3rem; overflow-wrap: anywhere; }
        .example-label {
          font-family: var(--mono);
          font-weight: 500;
          font-size: 0.75rem;
          text-transform: uppercase;
          letter-spacing: 0.1em;
          margin: 1.1rem 0 0.3rem;
        }
        .example-explanation { font-size: 0.93em; color: var(--dim); margin: 0.35rem 0 0.6rem; }
        .fires-block pre { background: var(--alert-bg); border-color: var(--alert-line); }
        .clean-block pre { background: var(--ok-bg); border-color: var(--ok-line); }
        .fires-label { color: var(--alert); }
        .clean-label { color: var(--ok); }
        .rule-key { color: var(--faint); font-size: 0.85em; margin: 0 0 1rem; }
        .rule-key code { overflow-wrap: anywhere; }
        .filter { margin: 0 0 1.4rem; }
        .filter label {
          display: block;
          font-family: var(--mono);
          font-size: 0.75rem;
          text-transform: uppercase;
          letter-spacing: 0.1em;
          color: var(--faint);
          margin-bottom: 0.4rem;
        }
        .filter input {
          width: 100%;
          max-width: 34rem;
          font: inherit;
          color: var(--fg);
          background: var(--pane);
          border: 1px solid var(--edge);
          border-radius: 10px;
          padding: 0.6rem 0.85rem;
        }
        .filter-count { font-family: var(--mono); font-size: 0.8rem; color: var(--faint); min-height: 1.3em; margin: 0.4rem 0 0; }
        .jump ul { list-style: none; padding: 0; margin: 0 0 1rem; display: flex; flex-wrap: wrap; gap: 0.45rem; }
        .jump a {
          display: inline-flex;
          align-items: center;
          gap: 0.45rem;
          padding: 0.32rem 0.75rem;
          border-radius: 100px;
          border: 1px solid var(--edge);
          background: var(--pane);
          color: var(--fg);
          font-size: 0.86rem;
        }
        .jump a:hover { text-decoration: none; border-color: var(--signal-line); background: var(--signal-bg); }
        .count { font-family: var(--mono); font-size: 0.75rem; font-weight: 500; color: var(--faint); white-space: nowrap; }
        .family-section h2 { display: flex; align-items: baseline; justify-content: space-between; gap: 1rem; }
        .family-blurb { color: var(--dim); max-width: 75ch; margin: 0 0 0.4rem; }
        .rule-group h3 {
          font-family: var(--mono);
          font-size: 0.75rem;
          font-weight: 500;
          text-transform: uppercase;
          letter-spacing: 0.1em;
          color: var(--faint);
          margin: 1.4rem 0 0.2rem;
        }
        .rule-list { list-style: none; padding: 0; margin: 0; }
        .rule-list li { padding: 0.6rem 0; border-top: 1px solid var(--edge-soft); }
        .rule-list li:first-child { border-top: none; }
        .rule-list .id { font-weight: 600; }
        .rule-list .rule-key { margin: 0 0 0 0.35rem; font-size: 0.75rem; }
        .rule-list .snippet { display: block; color: var(--dim); font-size: 0.92em; margin-top: 0.15rem; max-width: 80ch; overflow-wrap: anywhere; }
        .filter-empty { color: var(--dim); }
        footer { margin-top: 4rem; padding-top: 1.4rem; border-top: 1px solid var(--edge-soft); color: var(--faint); font-size: 0.85rem; }
        @media (max-width: 560px) {
          .rule-list .rule-key { display: block; margin: 0.15rem 0 0; }
        }
        @media print {
          .topbar, .skip, .filter, .jump { display: none; }
          body { background: #ffffff; color: #000000; }
        }
        """;
}
