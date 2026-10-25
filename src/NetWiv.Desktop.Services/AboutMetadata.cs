namespace NetWiv.Desktop.Services;

/// <summary>Plain-text About content retained by immutable menu snapshots. Limits count UTF-16 code units.</summary>
public sealed record AboutMetadata
{
    private IReadOnlyList<string> authors = Array.Empty<string>();
    public string? Name { get; init; }
    public string? Version { get; init; }
    public string? ShortVersion { get; init; }
    public IReadOnlyList<string> Authors
    {
        get => authors;
        init
        {
            ArgumentNullException.ThrowIfNull(value);
            if (value.Count > 64) throw new ArgumentException("About content supports at most 64 authors.", nameof(value));
            var copy = new string[value.Count];
            for (var i = 0; i < copy.Length; i++)
            {
                var author = value[i];
                if (author is null || author.Length > 256 || author.Contains('\0')) throw new ArgumentException("Invalid About author text.", nameof(value));
                copy[i] = author;
            }
            authors = Array.AsReadOnly(copy);
        }
    }
    public string? Comments { get; init; }
    public string? Copyright { get; init; }
    public string? License { get; init; }
    public string? Website { get; init; }
    public string? WebsiteLabel { get; init; }
    public string? Credits { get; init; }
    public PixelBuffer? Icon { get; init; }

    internal string? FullVersion => Version is null ? ShortVersion : ShortVersion is null ? Version : $"{Version} ({ShortVersion})";
    internal void Validate()
    {
        var total = 0;
        void Text(string? value, int limit)
        {
            if (value is null) return;
            if (value.Length > limit || value.Contains('\0')) throw new ArgumentException("About text exceeds its limit or contains NUL.");
            total = checked(total + value.Length);
        }
        Text(Name, 256); Text(Version, 256); Text(ShortVersion, 256); Text(WebsiteLabel, 256);
        Text(Comments, 16384); Text(Copyright, 16384); Text(License, 16384); Text(Credits, 16384); Text(Website, 2048);
        if (Authors.Count > 64) throw new ArgumentException("About content supports at most 64 authors.");
        foreach (var author in Authors) { ArgumentNullException.ThrowIfNull(author); Text(author, 256); }
        if (total > 65536) throw new ArgumentException("About text supports at most 65536 UTF-16 code units in total.");
        if (Website is not null && (!Uri.TryCreate(Website, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(uri.UserInfo)))
            throw new ArgumentException("The About website must be an absolute HTTP or HTTPS URI without credentials.");
        if (Icon is { } icon && (icon.Width > 256 || icon.Height > 256)) throw new ArgumentException("An About icon must be at most 256 by 256 pixels.");
    }

    internal string PlainText()
    {
        var lines = new List<string>();
        void Add(string label, string? value) { if (value is not null) lines.Add(label + value); }
        Add("Name: ", Name); Add("Version: ", FullVersion);
        if (Authors.Count != 0) Add("Authors: ", string.Join(", ", Authors));
        Add("License: ", License);
        Add("Website: ", WebsiteLabel is null ? Website : Website is null ? WebsiteLabel : WebsiteLabel + " " + Website);
        Add("", Comments); Add("", Copyright); Add("", Credits);
        return string.Join(Environment.NewLine, lines);
    }
}
