namespace Glacier.Pdf.Tests.Fixtures;

using System;
using System.IO;
using System.Runtime.InteropServices;

internal static class TestFontResolver
{
    public static (string Path, string FamilyName)? FindPrimaryMonospace()
    {
        (string Path, string Family)[] candidates =
        [
            (@"C:\Windows\Fonts\cour.ttf", "Courier New"),
            ("/usr/share/fonts/truetype/liberation/LiberationMono-Regular.ttf", "Liberation Mono"),
            ("/usr/share/fonts/liberation-mono/LiberationMono-Regular.ttf", "Liberation Mono"),
            ("/usr/share/fonts/truetype/dejavu/DejaVuSansMono.ttf", "DejaVu Sans Mono"),
            ("/usr/share/fonts/TTF/DejaVuSansMono.ttf", "DejaVu Sans Mono"),
            ("/System/Library/Fonts/Courier.ttc", "Courier"),
        ];

        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate.Path))
            {
                return candidate;
            }
        }

        return null;
    }

    public static (string Path, string FamilyName)? FindSecondaryMonospace()
    {
        (string Path, string Family)[] candidates =
        [
            (@"C:\Windows\Fonts\consola.ttf", "Consolas"),
            ("/usr/share/fonts/truetype/dejavu/DejaVuSansMono.ttf", "DejaVu Sans Mono"),
            ("/usr/share/fonts/truetype/noto/NotoSansMono-Regular.ttf", "Noto Sans Mono"),
            ("/usr/share/fonts/TTF/DejaVuSansMono.ttf", "DejaVu Sans Mono"),
        ];

        foreach (var candidate in candidates)
        {
            if (File.Exists(candidate.Path))
            {
                return candidate;
            }
        }

        return null;
    }

    public static string RequirePrimaryMonospacePath()
    {
        var found = FindPrimaryMonospace();
        if (found is not null) return found.Value.Path;
        throw new FileNotFoundException(
            $"No primary monospace TrueType font found on {RuntimeInformation.OSDescription}. Install fonts-liberation or fonts-dejavu-core.");
    }
}
