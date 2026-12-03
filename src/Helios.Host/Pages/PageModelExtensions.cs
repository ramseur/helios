// SPDX-License-Identifier: BUSL-1.1
using Helios.Host.Auth;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Helios.Host.Pages;

public static class PageModelExtensions
{
    /// <summary>
    /// Shows a failed <see cref="AccountResult"/> on the page. Field errors (keyed "userName", "password", ...)
    /// attach to the matching bound property under <paramref name="prefix"/>; other failures show as a general message.
    /// </summary>
    public static void AddAccountErrors(this PageModel page, AccountResult result, string prefix = "Input")
    {
        if (result.Errors is not null)
        {
            foreach (var (field, messages) in result.Errors)
            {
                var property = $"{char.ToUpperInvariant(field[0])}{field[1..]}";
                var key = prefix.Length == 0 ? property : $"{prefix}.{property}";
                foreach (var message in messages) page.ModelState.AddModelError(key, message);
            }
        }

        if (result.Message is not null) page.ModelState.AddModelError(string.Empty, result.Message);
    }
}
