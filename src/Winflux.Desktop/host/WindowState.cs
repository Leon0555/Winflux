using System.Text.Json;
using System.Text.Json.Serialization;

// Only these three preferences are durable. Rules, consent and passwords remain
// with the service. A damaged preferences file must not auto-start the proxy.
internal sealed record WindowPreferences(
    [property: JsonRequired] string theme,
    [property: JsonRequired] string palette,
    [property: JsonRequired] bool auto)
{
    static readonly string Home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Winflux");
    static readonly string FileName = Path.Combine(Home, "appearance.json");
    internal static readonly WindowPreferences Defaults = new("light", "ember", false);
    internal static WindowPreferences Parse(JsonElement input)
    {
        var value = input.Deserialize<WindowPreferences>();
        return value is { theme: "light" or "dark" or "system", palette: "ember" or "blue" }
            ? value : throw new InvalidDataException("Invalid window preferences.");
    }

    public static WindowPreferences? Read()
    {
        try
        {
            using var file = File.OpenRead(FileName);
            if (file.Length > 1024) return Defaults;
            using var doc = JsonDocument.Parse(file);
            return Parse(doc.RootElement);
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return null; // First launch, including migration from the previous desktop.
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            return Defaults;
        }
    }

    public bool Save()
    {
        var temp = Path.Combine(Home, $"appearance-{Guid.NewGuid():N}.tmp");
        try
        {
            Directory.CreateDirectory(Home);
            using (var file = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                JsonSerializer.Serialize(file, this);
            File.Move(temp, FileName, true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            return false;
        }
    }
}

// Rebuild a view-only snapshot instead of retaining arbitrary renderer data.
internal static class TrayView
{
    public static object? Capture(JsonElement view)
    {
        if (view.ValueKind != JsonValueKind.Object || view.GetRawText().Length > 131072) return null;
        try
        {
            string? page = view.GetProperty("page").GetString();
            if (page is not ("概览" or "规则" or "代理" or "连接" or "设置")) return null;
            var rail = view.GetProperty("manualRail");
            var selection = view.GetProperty("filter");
            object? filter = selection.ValueKind == JsonValueKind.String ? selection.GetString() :
                new { path = selection.GetProperty("path").GetString(),
                    ruleId = selection.TryGetProperty("ruleId", out var id) && id.ValueKind == JsonValueKind.String
                        && id.TryGetGuid(out var rule) ? rule.ToString() : null };
            return new
            {
                page,
                manualRail = rail.ValueKind == JsonValueKind.Null ? (bool?)null : rail.GetBoolean(),
                filter,
                onlyThisRun = view.GetProperty("onlyThisRun").GetBoolean(),
                ruleQuery = view.GetProperty("ruleQuery").GetString(),
                collapsed = view.GetProperty("collapsed").EnumerateArray().Select(x => x.GetString()).ToArray()
            };
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or JsonException)
        {
            return null;
        }
    }
}
