namespace RC.Diagnostics.Wire;

internal static class RouteText
{
    /// <summary>
    /// Replaces numbers, GUIDs and long hex values in a path with {id}, so calls to the same place group together.
    /// </summary>
    public static string Normalise(string path)
    {
        var parts = path.Split('/');
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            if (part.Length > 0 && (part.All(char.IsAsciiDigit) || Guid.TryParse(part, out _)
                || (part.Length >= 16 && part.All(char.IsAsciiHexDigit))))
            {
                parts[i] = "{id}";
            }
        }
        return string.Join('/', parts);
    }
}
