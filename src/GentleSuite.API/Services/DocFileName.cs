using System.Text.RegularExpressions;

namespace GentleSuite.Infrastructure.Services;

/// <summary>Sprechende Dateinamen für Downloads, z. B. "Rechnung_RE-0065_Kaymak-Bau.pdf" – nie die interne Id.</summary>
public static class DocFileName
{
    /// <summary>Teile mit "_" verbunden; leere Teile entfallen. Umlaute bleiben (ASP.NET sendet filename* als UTF-8).</summary>
    public static string Build(string extension, params string?[] parts)
    {
        var name = string.Join("_", parts.Select(Clean).Where(p => p.Length > 0));
        if (name.Length > 120) name = name[..120].TrimEnd('-', '_');
        return (name.Length == 0 ? "Dokument" : name) + extension;
    }

    /// <summary>Entfernt Zeichen, die in Dateinamen nicht erlaubt sind; Leerzeichen werden zu "-".</summary>
    public static string Clean(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        var t = Regex.Replace(s.Trim(), @"[\\/:*?""<>|\x00-\x1F]+", "");
        t = Regex.Replace(t, @"[\s_]+", "-");
        t = Regex.Replace(t, @"-{2,}", "-").Trim('-', '.');
        return t.Length > 60 ? t[..60].TrimEnd('-') : t;
    }

    public static string ContentType(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".pdf" => "application/pdf",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        ".xml" => "application/xml",
        _ => "application/octet-stream"
    };
}
