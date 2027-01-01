namespace ShipLean.Backups;

// ---------- C1 Options: every name that differs per app. Nothing else in the package may spell a product name.
// Product: lowercase letters, digits and hyphens ("shiplean"). It names dump objects, temporary files, the probe object
// and pg_dump's application name. DisplayName ("ShipLean") is only for messages people read. SettingsPrefix
// ("SHIPLEAN_BACKUP_") comes before TEMP, PG_DUMP and PASSPHRASE.
public sealed record BackupsOptions(string Product, string DisplayName, string SettingsPrefix)
{
    private readonly string _product = ValidProduct(Product);
    private readonly string _settingsPrefix = ValidSettingsPrefix(SettingsPrefix);

    public string Product
    {
        get => _product;
        init => _product = ValidProduct(value);
    }

    public string SettingsPrefix
    {
        get => _settingsPrefix;
        init => _settingsPrefix = ValidSettingsPrefix(value);
    }

    public string MeterName { get; init; } = DisplayName;
    // What messages call the copied files, such as "attachments".
    public string FilesName { get; init; } = "files";
    public string RunsInstrument { get; init; } = $"{Product}.backup.runs";

    private static string ValidProduct(string product) =>
        !string.IsNullOrEmpty(product) && product.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-')
            ? product
            : throw new ArgumentException("Product may only hold lowercase letters, digits and hyphens.", nameof(product));

    private static string ValidSettingsPrefix(string settingsPrefix) =>
        !string.IsNullOrEmpty(settingsPrefix)
            ? settingsPrefix
            : throw new ArgumentException("SettingsPrefix can't be empty.", nameof(settingsPrefix));
}
