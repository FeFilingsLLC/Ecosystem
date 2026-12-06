using Fe.Core.Interfaces.S3;
using Fe.S3Client;

namespace ES.Vault;

/// <summary>
/// What the vault needs to know, in one place.
///
/// ⚠️ **It has no login of its own, by design.** It sits behind the estate's Nginx gate exactly like
/// ES.KB: the gate authenticates (`.htpasswd-vault`, one line per user), and this service trusts the
/// identity header the gate sets. That makes two things load-bearing rather than defence in depth —
/// the BIND and the FIREWALL — because anything that can reach the port directly can claim any
/// identity by setting a header. Both are therefore deliberate: the app listens on the LAN address,
/// and ufw admits only the proxy host.
/// </summary>
public sealed class VaultOptions
{
    /// <summary>What the pages call this vault. A deployment's own name; the compiled default is
    /// deliberately generic, because this repository is published.</summary>
    public string Brand { get; set; } = "Document vault";

    /// <summary>The identity header the gate fills from `$remote_user`.</summary>
    public string UserHeader { get; set; } = "X-Vault-User";

    /// <summary>Which bucket of the store this serves.</summary>
    public string Bucket { get; set; } = "fe-documents";

    /// <summary>How the store is reached FROM THIS HOST. Loopback on purpose: the S3 port is
    /// LAN-only and never fronted, so the traffic that carries the documents does not leave the box.</summary>
    public S3Config Store { get; set; } = new S3Config();

    /// <summary>The largest upload the SERVICE accepts. ⚠️ The gate's own body limit must be LARGER,
    /// or Nginx answers 413 before this service ever sees the file — which reads as the service
    /// refusing something it never received.</summary>
    public long MaxUploadBytes { get; set; } = 100L * 1024 * 1024;

    /// <summary>The catalog object: what the vault believes it holds, with a SHA-256 per document.
    /// Lives in the bucket so it travels with the documents, and starts with `_` so it is never
    /// listed as a document itself.</summary>
    public string CatalogKey { get; set; } = "_catalog/documents.json";

    /// <summary>Where a removed document goes. ⚠️ Removal MOVES the object here rather than deleting
    /// it: a click that promised a move must not be able to destroy a filed legal record.</summary>
    public const string TrashPrefix = "_trash/";

    /// <summary>The folder set: which folders exist and what they are called. Lives in the bucket so a
    /// deployment's filing scheme travels with its documents instead of being compiled in.</summary>
    public string FoldersKey { get; set; } = "_folders/folders.json";

    /// <summary>
    /// The folders a fresh bucket starts with. ⚠️ These are EXAMPLES, not a filing scheme: the real
    /// one belongs to whoever runs the deployment, and is edited through the folders page. Nothing
    /// here names a real company, because this repository is published.
    /// </summary>
    public List<FolderEntry> DefaultFolders { get; set; } = new()
    {
        new() { Path = "company/example/formation", Label = "Formation & entity" },
        new() { Path = "company/example/legal",     Label = "Legal & governance" },
        new() { Path = "company/example/tax",       Label = "Tax" },
        new() { Path = "company/example/finance",   Label = "Finance & bookkeeping" },
        new() { Path = "company/example/contracts", Label = "Contracts & agreements" },
        new() { Path = "company/example/insurance", Label = "Insurance" },
        new() { Path = "company/example/clients",   Label = "Clients & properties" },
        new() { Path = "operations/infrastructure", Label = "Network & addressing" },
        new() { Path = "operations/hardware",       Label = "Hardware, serials & warranties" },
        new() { Path = "operations/runbooks",       Label = "Runbooks & procedures" },
        new() { Path = "operations/receipts",       Label = "Receipts & invoices" },
    };


    /// <summary>`_trash/yyyy-MM-dd/<live key>`, so the trash sorts by the day it was emptied into.</summary>
    public string TrashKey(string liveKey)
        => TrashPrefix + DateTime.Now.ToString("yyyy-MM-dd") + "/" + liveKey;

    internal bool IsTrash(string key)
        => !string.IsNullOrWhiteSpace(key) && key.StartsWith(TrashPrefix, StringComparison.Ordinal);

    /// <summary>The live key a trash key was made from: strip `_trash/` and its date segment.</summary>
    internal string LiveKey(string trashKey)
    {
        string rest = trashKey.Substring(TrashPrefix.Length);
        int slash = rest.IndexOf('/');

        return slash >= 0 && slash < rest.Length - 1 ? rest.Substring(slash + 1) : "";
    }

    /// <summary>What a person may browse and fetch. `.env` files are not documents, and neither are
    /// the store's own bookkeeping objects or this vault's catalog.</summary>
    public bool Showable(string key)
        => !string.IsNullOrWhiteSpace(key)
           && !key.StartsWith("_", StringComparison.Ordinal)
           && !key.StartsWith("/", StringComparison.Ordinal)
           && !key.Contains("..", StringComparison.Ordinal)
           && key.Length <= 400;

    public static VaultOptions Load()
    {
        VaultOptions options = new VaultOptions();

        options.Bucket = Environment.GetEnvironmentVariable("VAULT_BUCKET") ?? options.Bucket;

        options.Brand = Environment.GetEnvironmentVariable("VAULT_BRAND") ?? options.Brand;

        string storeUrl = Environment.GetEnvironmentVariable("VAULT_STORE_URL") ?? "http://127.0.0.1:9000";
        string secretsPath = Environment.GetEnvironmentVariable("VAULT_SECRETS")
                             ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                                             ".secrets", "objectstore.env");

        string maxRaw = Environment.GetEnvironmentVariable("VAULT_MAX_UPLOAD_BYTES");
        if (long.TryParse(maxRaw, out long max) && max > 0)
            options.MaxUploadBytes = max;

        // ⚠️ Read from the file the store's own tooling uses, in-process. The values never travel
        // through the environment of a child, a log line, or a response — only into the client.
        Dictionary<string, string> secrets = ReadEnvFile(secretsPath);

        options.Store = new S3Config
        {
            ServiceURL = storeUrl,
            ServiceName = "fe-object-store",
            APIKey = secrets.TryGetValue("S3_ACCESS_KEY", out string key) ? key : "",
            GatewaySecret = secrets.TryGetValue("S3_SECRET_KEY", out string secret) ? secret : "",
            TimeoutSeconds = 300,
        };

        return options;
    }

    /// <summary>KEY=value lines, quotes stripped. Never logged and never returned.</summary>
    internal static Dictionary<string, string> ReadEnvFile(string path)
    {
        Dictionary<string, string> values = new Dictionary<string, string>(StringComparer.Ordinal);

        try
        {
            if (!File.Exists(path))
                return values;

            foreach (string raw in File.ReadAllLines(path))
            {
                string line = raw.Trim();

                if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal))
                    continue;

                int split = line.IndexOf('=');

                if (split <= 0)
                    continue;

                values[line.Substring(0, split).Trim()] =
                    line.Substring(split + 1).Trim().Trim('"');
            }
        }
        catch (Exception)
        {
            // An unreadable secrets file is reported by the calls that then fail, with the store's
            // own error — not by a crash at start-up that names nothing.
        }

        return values;
    }
}
