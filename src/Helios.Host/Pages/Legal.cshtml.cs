// SPDX-License-Identifier: BUSL-1.1
using Markdig;
using Microsoft.AspNetCore.Html;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Helios.Host.Pages;

/// <summary>Shows the repository's LEGAL.md. Anyone can read it, including before they have an account.</summary>
public sealed class LegalModel : PageModel
{
    private static readonly Lazy<HtmlString> Rendered = new(Render);

    public HtmlString Html => Rendered.Value;

    private static HtmlString Render()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "LEGAL.md");
        if (!System.IO.File.Exists(path)) return new HtmlString("<p>The Legal Notice file is missing from this installation. See LEGAL.md in the project.</p>");

        // Raw HTML in the file is ignored, so only Markdown formatting is rendered.
        var pipeline = new MarkdownPipelineBuilder().DisableHtml().Build();
        return new HtmlString(Markdown.ToHtml(System.IO.File.ReadAllText(path), pipeline));
    }
}
