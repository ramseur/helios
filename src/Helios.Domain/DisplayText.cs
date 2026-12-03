// SPDX-License-Identifier: BUSL-1.1
using System.Globalization;

namespace Helios.Domain;

/// <summary>Rules for text people type that is shown to others (app and category names).</summary>
public static class DisplayText
{
    /// <summary>
    /// True if the text has a control character or an invisible formatting one (zero-width, or the ones that turn text around), which can make
    /// one name look like another or a line of the audit log look like something it is not.
    /// </summary>
    public static bool HasHiddenCharacters(string text) =>
        text.Any(c => char.IsControl(c) || CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator);

    public const string HiddenCharactersMessage = "A name can't contain control, invisible or direction-changing characters.";
}
