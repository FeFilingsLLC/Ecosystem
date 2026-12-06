using Fe.Core.Interfaces.S3;
using System.Net;
using System.Text;

namespace ES.Vault;

/// <summary>One line of a verification run: what was checked, and what was found.</summary>
internal sealed record VerifyRow(string Key, string Outcome, bool Ok, string Detail);

/// <summary>
/// The pages: what is in the vault, a way to put something in it, a way to take it out, what has been
/// taken out, and the check that the store still holds what the catalog says.
///
/// Server-rendered HTML on purpose — a file manager holds no interactive state worth a WebSocket, and
/// a plain page is reachable through the gate without depending on the upgrade being forwarded. It
/// also makes the whole thing verifiable with curl.
/// </summary>
internal static class Page
{
    /// <summary>Set once at start-up from VaultOptions.Brand. The product is published, so its
    /// chrome cannot be one company's name.</summary>
    internal static string Brand = "Document vault";

    internal const string Style = """
        :root { color-scheme: light dark; }
        * { box-sizing: border-box; }
        body { margin: 0; font: 15px/1.5 system-ui, -apple-system, Segoe UI, Roboto, sans-serif;
               background: #f6f4ef; color: #241f18; }
        header { background: #2b241c; color: #f2ece0; padding: 14px 22px; display: flex;
                 justify-content: space-between; align-items: baseline; gap: 14px; }
        header .brand { font-weight: 600; letter-spacing: .01em; }
        header nav a { color: #f2ece0; opacity: .75; text-decoration: none; font-size: 13px;
                       margin-right: 14px; }
        header nav a:hover { opacity: 1; text-decoration: underline; }
        header .who { font-size: 13px; opacity: .8; }
        main { max-width: 1000px; margin: 0 auto; padding: 22px; }
        h1 { font-size: 20px; margin: 0 0 4px; }
        p.lede { color: #5c5346; margin: 0 0 18px; }
        .panel { background: #fff; border: 1px solid #ded7c9; border-radius: 8px; padding: 16px;
                 margin-bottom: 18px; }
        .notice { border-radius: 6px; padding: 10px 12px; margin-bottom: 14px; font-size: 14px; }
        .notice.ok  { background: #e8f3e6; border: 1px solid #bcd9b5; }
        .notice.bad { background: #fbeaea; border: 1px solid #e2b7b7; }
        table { width: 100%; border-collapse: collapse; }
        th, td { text-align: left; padding: 9px 8px; border-bottom: 1px solid #eee7da; }
        th { font-size: 12px; text-transform: uppercase; letter-spacing: .04em; color: #6b6152; }
        tbody.group th { background: #faf7f1; font-size: 12px; color: #5c5346;
                         text-transform: uppercase; letter-spacing: .05em; padding-top: 14px;
                         border-bottom: 1px solid #ded7c9; }
        td.name a { color: #14508c; text-decoration: none; font-weight: 500; }
        td.name a:hover { text-decoration: underline; }
        td.num, td.when { white-space: nowrap; color: #5c5346; font-size: 13px; }
        .mono { font-family: ui-monospace, SFMono-Regular, Menlo, monospace; }
        .hash { font-family: ui-monospace, SFMono-Regular, Menlo, monospace; font-size: 12px;
                color: #7a7062; }
        form.upload { display: flex; gap: 10px; align-items: flex-end; flex-wrap: wrap; }
        form.upload label { display: flex; flex-direction: column; gap: 4px; font-size: 12px;
                            color: #6b6152; text-transform: uppercase; letter-spacing: .04em; }
        input, select { font: inherit; padding: 6px 8px; border: 1px solid #cfc6b6;
                        border-radius: 6px; background: #fffdf8; color: inherit; }
        input[type=text] { min-width: 230px; }
        button { font: inherit; padding: 7px 14px; border-radius: 6px; border: 1px solid #2b241c;
                 background: #2b241c; color: #f2ece0; cursor: pointer; }
        button.ghost { background: transparent; color: #2b241c; }
        button.danger { background: transparent; color: #9c2a2a; border-color: #d9b3b3; }
        .hint { color: #6b6152; font-size: 13px; margin: 10px 0 0; }
        .empty { color: #6b6152; padding: 18px 0; }
        .toolbar { display: flex; gap: 12px; align-items: center; justify-content: space-between;
                   flex-wrap: wrap; margin-bottom: 10px; }
        .toolbar .meta { color: #6b6152; font-size: 13px; }
        footer { max-width: 1000px; margin: 0 auto; padding: 0 22px 30px; color: #7a7062; font-size: 12px; }
        """;

    private const string FilterScript = """
        <script>
        (function () {
          var q = document.getElementById('q');
          if (!q) return;
          q.addEventListener('input', function () {
            var t = q.value.toLowerCase();
            document.querySelectorAll('tbody.group').forEach(function (g) {
              var shown = 0;
              g.querySelectorAll('tr.item').forEach(function (r) {
                var hit = r.textContent.toLowerCase().indexOf(t) >= 0;
                r.style.display = hit ? '' : 'none';
                if (hit) shown++;
              });
              g.style.display = shown ? '' : 'none';
            });
          });
        })();
        </script>
        """;

    // ------------------------------------------------ the vault

    internal static string List(VaultOptions options, string actor, IList<S3ObjectInfo> objects,
                                Catalog catalog, FolderSet folders, string notice, bool isError,
                                string csrf, string bucket)
    {
        StringBuilder html = Shell(actor, "Document vault");

        html.Append("<main>");
        html.Append("<h1>").Append(E(bucket)).Append("</h1>");
        html.Append("<p class=\"lede\">Company and homelab documents, kept in the LAN object store. ")
            .Append("Filed, hashed, and removable only to the trash.</p>");

        Notice(html, notice, isError);

        // ---- upload
        html.Append("<div class=\"panel\">")
            .Append("<form class=\"upload\" method=\"post\" action=\"/upload\" enctype=\"multipart/form-data\">")
            .Append("<input type=\"hidden\" name=\"_token\" value=\"").Append(E(csrf)).Append("\">")
            .Append("<label>Collection <select name=\"category\">");

        string optGroup = "";

        foreach (FolderEntry category in folders.Folders)
        {
            if (!string.Equals(optGroup, category.Group, StringComparison.Ordinal))
            {
                if (optGroup.Length > 0)
                    html.Append("</optgroup>");

                html.Append("<optgroup label=\"").Append(E(category.Group)).Append("\">");
                optGroup = category.Group;
            }

            // NOTE: an optgroup label is NOT visible while the select is closed, and "Formation and
            // entity" alone does not say WHOSE -- with two LLCs filing into one bucket that is how a
            // document lands in the wrong company's folder. The entity is in the option text too.
            html.Append("<option value=\"").Append(E(category.Path)).Append("\">")
                .Append(E($"{category.Group} — {category.Label}")).Append("</option>");
        }

        if (optGroup.Length > 0)
            html.Append("</optgroup>");

        html.Append("</select></label>")
            .Append("<label>Document date <input type=\"date\" name=\"docdate\" value=\"")
            .Append(E(DateTime.Now.ToString("yyyy-MM-dd"))).Append("\" required></label>")
            .Append("<label>Name it <input type=\"text\" name=\"title\" required ")
            .Append("placeholder=\"articles of organization\"></label>")
            .Append("<label>File <input type=\"file\" name=\"file\" required></label>")
            .Append("<button type=\"submit\">File it</button>")
            .Append("</form>")
            .Append("<p class=\"hint\">Filed as <span class=\"mono\">")
            .Append(E("company/<entity>/<category>/YYYY-MM-DD__name.ext")).Append("</span>. A name already in use is ")
            .Append("kept as a new version (<span class=\"mono\">__v2</span>) — a re-scan never ")
            .Append("overwrites a filed document. Largest ").Append(E(Human(options.MaxUploadBytes)))
            .Append(".</p>")
            .Append("</div>");

        // ---- what is there
        html.Append("<div class=\"panel\">");
        html.Append("<div class=\"toolbar\"><span class=\"meta\">")
            .Append(objects.Count).Append(objects.Count == 1 ? " document" : " documents")
            .Append(" · ").Append(E(Human(objects.Sum(o => o.Size)))).Append("</span>")
            .Append("<input id=\"q\" type=\"text\" placeholder=\"filter\" aria-label=\"Filter documents\">")
            .Append("</div>");

        if (objects.Count == 0)
        {
            html.Append("<div class=\"empty\">Nothing is stored yet. The first upload appears here.</div>");
        }
        else
        {
            html.Append("<table>");

            foreach (IGrouping<string, S3ObjectInfo> group in Group(objects, folders))
            {
                html.Append("<tbody class=\"group\"><tr><th colspan=\"5\">")
                    .Append(E(folders.LabelFor(group.Key))).Append("</th></tr>");

                foreach (S3ObjectInfo o in group)
                {
                    string url = "/download?key=" + Uri.EscapeDataString(o.Key);
                    string hash = catalog.Find(o.Key)?.Sha256 ?? "";

                    html.Append("<tr class=\"item\">")
                        .Append("<td class=\"name\" title=\"").Append(E(o.Key)).Append("\">")
                        .Append("<a href=\"").Append(E(url)).Append("\">")
                        .Append(E(DocumentKey.NameOf(o.Key))).Append("</a></td>")
                        .Append("<td class=\"num\">").Append(E(Human(o.Size))).Append("</td>")
                        .Append("<td class=\"when\">")
                        .Append(E(o.LastModified == default ? "—" : o.LastModified.LocalDateTime.ToString("yyyy-MM-dd")))
                        .Append("</td>")
                        .Append("<td class=\"hash\" title=\"").Append(E(hash.Length > 0 ? hash : "not in the catalog"))
                        .Append("\">").Append(E(hash.Length >= 12 ? hash.Substring(0, 12) + "…" : (hash.Length > 0 ? hash : "—")))
                        .Append("</td>")
                        .Append("<td><form method=\"post\" action=\"/delete\" onsubmit=\"return confirm('Move ")
                        .Append(E(JsSafe(DocumentKey.NameOf(o.Key)))).Append(" to the trash?')\">")
                        .Append("<input type=\"hidden\" name=\"_token\" value=\"").Append(E(csrf)).Append("\">")
                        .Append("<input type=\"hidden\" name=\"key\" value=\"").Append(E(o.Key)).Append("\">")
                        .Append("<button class=\"danger\" type=\"submit\">Remove</button>")
                        .Append("</form></td></tr>");
                }

                html.Append("</tbody>");
            }

            html.Append("</table>");
        }

        html.Append("</div>");
        html.Append("<div class=\"panel\"><div class=\"toolbar\"><span class=\"meta\">Integrity</span>")
            .Append("<form method=\"get\" action=\"/verify\"><button class=\"ghost\" type=\"submit\">")
            .Append("Verify every document against the catalog</button></form>")
            .Append("</div><p class=\"hint\">Re-reads every object and compares its SHA-256 with the ")
            .Append("hash recorded when it was filed. Read-only: nothing is changed by checking.</p></div>");
        html.Append("</main>");

        html.Append(FilterScript);

        return Finish(html);
    }

    // ------------------------------------------------ the trash

    internal static string Trash(string actor, IList<S3ObjectInfo> objects,
                                 string notice, bool isError, string csrf, string bucket)
    {
        StringBuilder html = Shell(actor, "Document vault — trash");

        html.Append("<main>");
        html.Append("<h1>Trash — ").Append(E(bucket)).Append("</h1>");
        html.Append("<p class=\"lede\">Removed documents are moved here rather than deleted. ")
            .Append("Restore puts one back under its original name; nothing here is ever ")
            .Append("overwritten.</p>");

        Notice(html, notice, isError);

        html.Append("<div class=\"panel\">");

        if (objects.Count == 0)
        {
            html.Append("<div class=\"empty\">The trash is empty.</div>");
        }
        else
        {
            html.Append("<table><thead><tr><th>Document</th><th>Size</th><th>Removed</th><th></th>")
                .Append("</tr></thead><tbody>");

            foreach (S3ObjectInfo o in objects.OrderByDescending(o => o.LastModified))
            {
                html.Append("<tr class=\"item\">")
                    .Append("<td class=\"name\" title=\"").Append(E(o.Key)).Append("\">")
                    .Append(E(o.Key.Substring(VaultOptions.TrashPrefix.Length))).Append("</td>")
                    .Append("<td class=\"num\">").Append(E(Human(o.Size))).Append("</td>")
                    .Append("<td class=\"when\">")
                    .Append(E(o.LastModified == default ? "—" : o.LastModified.LocalDateTime.ToString("yyyy-MM-dd")))
                    .Append("</td>")
                    .Append("<td><form method=\"post\" action=\"/restore\">")
                    .Append("<input type=\"hidden\" name=\"_token\" value=\"").Append(E(csrf)).Append("\">")
                    .Append("<input type=\"hidden\" name=\"key\" value=\"").Append(E(o.Key)).Append("\">")
                    .Append("<button class=\"ghost\" type=\"submit\">Restore</button>")
                    .Append("</form></td></tr>");
            }

            html.Append("</tbody></table>");
        }

        html.Append("</div></main>");

        return Finish(html);
    }

    // ------------------------------------------------ the check

    internal static string Verification(string actor, IList<VerifyRow> rows, int catalogEntries,
                                        string bucket, long bytesRead)
    {
        int ok = rows.Count(r => r.Ok);
        int bad = rows.Count - ok;

        StringBuilder html = Shell(actor, "Document vault — verification");

        html.Append("<main>");
        html.Append("<h1>Verification — ").Append(E(bucket)).Append("</h1>");
        html.Append("<p class=\"lede\">Every live object read back from the store and hashed, ")
            .Append("compared with the hash recorded when it was filed.</p>");

        html.Append("<div class=\"notice ").Append(bad == 0 ? "ok" : "bad").Append("\">")
            .Append(ok).Append(" of ").Append(rows.Count).Append(" documents match the catalog")
            .Append(bad == 0 ? "." : $" — {bad} need attention.")
            .Append(" ").Append(E(Human(bytesRead))).Append(" read; catalog holds ")
            .Append(catalogEntries).Append(catalogEntries == 1 ? " entry." : " entries.")
            .Append("</div>");

        if (rows.Count > 0)
        {
            html.Append("<div class=\"panel\"><table><thead><tr><th>Document</th><th>Result</th>")
                .Append("<th>Detail</th></tr></thead><tbody>");

            foreach (VerifyRow row in rows.OrderBy(r => r.Ok))
            {
                html.Append("<tr class=\"item\">")
                    .Append("<td class=\"name mono\">").Append(E(row.Key)).Append("</td>")
                    .Append("<td>").Append(row.Ok ? "match" : "<strong>" + E(row.Outcome) + "</strong>")
                    .Append("</td>")
                    .Append("<td class=\"hash\">").Append(E(row.Detail)).Append("</td></tr>");
            }

            html.Append("</tbody></table></div>");
        }

        html.Append("<p><a href=\"/\">Back to the vault</a></p></main>");

        return Finish(html);
    }

    // ------------------------------------------------ the store, literally

    /// <summary>
    /// The bucket as the STORE sees it: every object, by its real key, plus the catalog.
    ///
    /// ⚠️ This page exists because the documents view is a *view*: it hides `_`-prefixed keys by
    /// design, groups by category, and shows a document's name rather than its key. An operator who
    /// wants to know "is the page showing me everything?" needs a place where the answer is the raw
    /// listing — otherwise the only way to check is to sign in to the box and curl the API.
    /// </summary>
    internal static string Store(string actor, IList<S3ObjectInfo> objects, Catalog catalog, string bucket)
    {
        StringBuilder html = Shell(actor, "Document vault — store");

        int documents = objects.Count(o => !o.Key.StartsWith("_", StringComparison.Ordinal));
        int bookkeeping = objects.Count - documents;

        html.Append("<main>");
        html.Append("<h1>Store — ").Append(E(bucket)).Append("</h1>");
        html.Append("<p class=\"lede\">Every object in the bucket, at its literal key, and the ")
            .Append("catalog the vault verifies against. Nothing is filtered here.</p>");

        html.Append("<div class=\"notice ok\">").Append(objects.Count)
            .Append(objects.Count == 1 ? " object" : " objects").Append(" — ")
            .Append(documents).Append(documents == 1 ? " document" : " documents").Append(", ")
            .Append(bookkeeping).Append(" store bookkeeping ")
            .Append(E(Human(objects.Sum(o => o.Size)))).Append(" in total.</div>");

        html.Append("<div class=\"panel\"><div class=\"toolbar\"><span class=\"meta\">File tree</span>")
            .Append("<span class=\"meta\">").Append(E("keys beginning with _ are the store's own"))
            .Append("</span></div><table>")
            .Append("<thead><tr><th>Key</th><th>Size</th><th>Stored</th><th></th></tr></thead><tbody>");

        Dir root = new Dir();

        foreach (S3ObjectInfo o in objects)
        {
            string[] parts = o.Key.Split('/');
            Dir current = root;

            for (int i = 0; i < parts.Length - 1; i++)
            {
                if (!current.Dirs.TryGetValue(parts[i], out Dir child))
                {
                    child = new Dir();
                    current.Dirs[parts[i]] = child;
                }

                current = child;
            }

            current.Files[parts[^1]] = o;
        }

        Accumulate(root);
        RenderDir(html, root, 0);

        html.Append("</tbody></table></div>");

        // ---- the catalog
        html.Append("<div class=\"panel\"><div class=\"toolbar\"><span class=\"meta\">Catalog</span>")
            .Append("<span class=\"meta\">").Append(catalog.Entries.Count)
            .Append(catalog.Entries.Count == 1 ? " entry" : " entries").Append(" · updated ")
            .Append(E(catalog.UpdatedUtc)).Append("</span></div>");

        if (catalog.Entries.Count == 0)
        {
            html.Append("<div class=\"empty\">The catalog is empty — nothing has been filed, or it ")
                .Append("has been emptied. Run Verify before trusting a count.</div>");
        }
        else
        {
            html.Append("<table><thead><tr><th>Key</th><th>SHA-256</th><th>Document date</th>")
                .Append("<th>Filed</th></tr></thead><tbody>");

            foreach (CatalogEntry entry in catalog.Entries.OrderBy(e => e.Key, StringComparer.Ordinal))
            {
                html.Append("<tr class=\"item\">")
                    .Append("<td class=\"name mono\" title=\"").Append(E(entry.Key)).Append("\">")
                    .Append(E(entry.Key)).Append("</td>")
                    .Append("<td class=\"hash\" title=\"").Append(E(entry.Sha256)).Append("\">")
                    .Append(E(entry.Sha256.Length >= 12 ? entry.Sha256.Substring(0, 12) + "…" : entry.Sha256))
                    .Append("</td>")
                    .Append("<td class=\"when\">").Append(E(entry.DocDate)).Append("</td>")
                    .Append("<td class=\"when\">").Append(E(entry.UploadedUtc))
                    .Append(entry.UploadedBy.Length > 0 ? " · " + E(entry.UploadedBy) : "")
                    .Append("</td></tr>");
            }

            html.Append("</tbody></table>");
        }

        html.Append("</div></main>");

        return Finish(html);
    }

    /// <summary>One directory in the file tree: subdirectories, files, and the totals for the heading.</summary>
    private sealed class Dir
    {
        internal readonly SortedDictionary<string, Dir> Dirs = new SortedDictionary<string, Dir>(StringComparer.Ordinal);
        internal readonly SortedDictionary<string, S3ObjectInfo> Files = new SortedDictionary<string, S3ObjectInfo>(StringComparer.Ordinal);
        internal long Bytes;
        internal int Count;
    }

    /// <summary>Fill in each directory's totals bottom-up, so a folder row can say how much is in it.</summary>
    private static void Accumulate(Dir dir)
    {
        dir.Bytes = 0;
        dir.Count = dir.Files.Count;

        foreach (S3ObjectInfo file in dir.Files.Values)
            dir.Bytes += file.Size;

        foreach (Dir child in dir.Dirs.Values)
        {
            Accumulate(child);
            dir.Bytes += child.Bytes;
            dir.Count += child.Count;
        }
    }

    private static void RenderDir(StringBuilder html, Dir dir, int depth)
    {
        string indent = "padding-left:" + (depth * 18) + "px";

        foreach (KeyValuePair<string, Dir> folder in dir.Dirs)
        {
            html.Append("<tr><td class=\"name\"><span style=\"").Append(indent).Append("\">")
                .Append(E(folder.Key + "/")).Append("</span></td>")
                .Append("<td class=\"num\">").Append(E(Human(folder.Value.Bytes))).Append("</td>")
                .Append("<td class=\"when\">").Append(folder.Value.Count)
                .Append(folder.Value.Count == 1 ? " object" : " objects").Append("</td><td></td></tr>");

            RenderDir(html, folder.Value, depth + 1);
        }

        foreach (KeyValuePair<string, S3ObjectInfo> file in dir.Files)
        {
            // ⚠️ Only the name is shown per row; the full key is the title, because a long key in a
            // table cell wraps into something unreadable and the tree already says where it is.
            html.Append("<tr class=\"item\"><td class=\"name\"><span style=\"").Append(indent).Append("\" title=\"")
                .Append(E(file.Value.Key)).Append("\">").Append(E(file.Key)).Append("</span></td>")
                .Append("<td class=\"num\">").Append(E(Human(file.Value.Size))).Append("</td>")
                .Append("<td class=\"when\">")
                .Append(E(file.Value.LastModified == default ? "—" : file.Value.LastModified.LocalDateTime.ToString("yyyy-MM-dd")))
                .Append("</td><td class=\"hash\">")
                .Append(file.Value.Key.StartsWith("_", StringComparison.Ordinal) ? "bookkeeping" : "")
                .Append("</td></tr>");
        }
    }

    /// <summary>A refusal page, for the cases where the request never reached a handler.</summary>
    /// <summary>
    /// The filing scheme itself: which folders exist, and the two actions that change it.
    ///
    /// ⚠️ Removal asks for the path to be TYPED, not confirmed with a button. A folder is a promise
    /// about where records live; a stray click on a list of names must not be able to break it, and a
    /// yes/no dialog is the same click twice.
    /// </summary>
    internal static string FolderAdmin(VaultOptions options, string actor, FolderSet folders,
                                       string notice, bool isError, string csrf, string bucket)
    {
        StringBuilder html = Shell(actor, "Folders");

        html.Append("<main>");
        html.Append("<h1>Folders</h1>");
        html.Append("<p class=\"lede\">Where documents are filed. A folder is a path of lower-case ")
            .Append("segments; a document lands under it as <span class=\"mono\">")
            .Append("&lt;folder&gt;/YYYY-MM-DD__name.ext</span>.</p>");

        Notice(html, notice, isError);

        // ---- create
        html.Append("<div class=\"panel\">")
            .Append("<h2>Add a folder</h2>")
            .Append("<form method=\"post\" action=\"/folders/create\">")
            .Append("<input type=\"hidden\" name=\"_token\" value=\"").Append(E(csrf)).Append("\">")
            .Append("<label>Path <input name=\"path\" placeholder=\"company/acme/tax\" ")
            .Append("pattern=\"[a-z0-9-]+(/[a-z0-9-]+){0,3}\" required></label> ")
            .Append("<label>Label <input name=\"label\" placeholder=\"Tax\"></label> ")
            .Append("<button type=\"submit\">Create</button>")
            .Append("</form>")
            .Append("<p class=\"hint\">The path is used verbatim as the object-key prefix, so it is ")
            .Append("lower-case letters, digits and hyphens only. Leave the label blank to derive it ")
            .Append("from the last segment.</p>")
            .Append("</div>");

        // ---- the folders that exist
        html.Append("<div class=\"panel\"><h2>").Append(folders.Folders.Count)
            .Append(" folder(s)</h2>");

        if (folders.Folders.Count == 0)
        {
            html.Append("<p>No folders exist yet. Documents cannot be filed until there is at least one.</p>");
        }
        else
        {
            html.Append("<table><tr><th>Folder</th><th>Label</th><th>Remove</th></tr>");

            foreach (FolderEntry folder in folders.Folders.OrderBy(f => f.Path, StringComparer.Ordinal))
            {
                html.Append("<tr><td class=\"mono\">").Append(E(folder.Path)).Append("</td><td>")
                    .Append(E(folder.Label)).Append("</td><td>")
                    .Append("<form method=\"post\" action=\"/folders/remove\" class=\"inline\">")
                    .Append("<input type=\"hidden\" name=\"_token\" value=\"").Append(E(csrf)).Append("\">")
                    .Append("<input type=\"hidden\" name=\"path\" value=\"").Append(E(folder.Path)).Append("\">")
                    .Append("<input name=\"confirm\" placeholder=\"type the path\" size=\"24\" required> ")
                    .Append("<button type=\"submit\" class=\"danger\">Remove</button>")
                    .Append("</form></td></tr>");
            }

            html.Append("</table>");
            html.Append("<p class=\"hint\">A folder is never removed while it holds documents or other ")
                .Append("folders. Removing one changes where NEW documents are filed; nothing already ")
                .Append("filed is moved or deleted.</p>");
        }

        html.Append("</div>");
        html.Append("<p class=\"hint\">The same two actions over the API, for a client that sends the ")
            .Append("identity header and <span class=\"mono\">X-Vault-Api: 1</span>:<br>")
            .Append("<span class=\"mono\">POST /folders/create {\"path\":\"company/acme/tax\",\"label\":\"Tax\"}</span><br>")
            .Append("<span class=\"mono\">POST /folders/remove {\"path\":\"company/acme/tax\",\"confirm\":\"company/acme/tax\"}</span></p>");
        html.Append("</main>");

        return Finish(html);
    }

    internal static string Refusal(string title, string detail)
    {
        StringBuilder html = Shell("", title);

        html.Append("<main><h1>").Append(E(title)).Append("</h1>")
            .Append("<div class=\"notice bad\">").Append(E(detail)).Append("</div>")
            .Append("<p><a href=\"/\">Back to the vault</a></p></main>");

        return Finish(html);
    }

    /// <summary>Bytes in a unit a person reads, not a number to divide in their head.</summary>
    internal static string Human(long bytes)
    {
        if (bytes < 1024) return bytes + " B";
        if (bytes < 1024L * 1024) return (bytes / 1024.0).ToString("0.#") + " KB";
        if (bytes < 1024L * 1024 * 1024) return (bytes / (1024.0 * 1024)).ToString("0.#") + " MB";
        return (bytes / (1024.0 * 1024 * 1024)).ToString("0.##") + " GB";
    }

    // ------------------------------------------------ helpers

    /// <summary>Documents grouped by folder, in the order the folders are declared.</summary>
    private static IEnumerable<IGrouping<string, S3ObjectInfo>> Group(IList<S3ObjectInfo> objects, FolderSet folders)
    {
        Dictionary<string, int> order = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (FolderEntry folder in folders.Folders)
            order[folder.Path] = folders.Order(folder.Path);

        return objects
            .GroupBy(o => DocumentKey.CategoryOf(o.Key))
            .OrderBy(g => order.TryGetValue(g.Key, out int i) ? i : int.MaxValue)
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => (IGrouping<string, S3ObjectInfo>)new OrderedGroup(g.Key, g.OrderBy(o => o.Key, StringComparer.Ordinal)));
    }

    private sealed class OrderedGroup : IGrouping<string, S3ObjectInfo>
    {
        private readonly IEnumerable<S3ObjectInfo> _items;

        internal OrderedGroup(string key, IEnumerable<S3ObjectInfo> items)
        {
            Key = key;
            _items = items;
        }

        public string Key { get; }

        public IEnumerator<S3ObjectInfo> GetEnumerator() => _items.GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private static StringBuilder Shell(string actor, string title)
    {
        StringBuilder html = new StringBuilder();

        html.Append("<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\">")
            .Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">")
            .Append("<title>").Append(E(title)).Append(" — ").Append(E(Brand)).Append("</title>")
            .Append("<style>").Append(Style).Append("</style></head><body>");

        html.Append("<header><span class=\"brand\">").Append(E(Brand)).Append("</span>")
            .Append("<nav><a href=\"/\">Documents</a><a href=\"/folders\">Folders</a><a href=\"/trash\">Trash</a><a href=\"/store\">Store</a></nav>")
            .Append("<span class=\"who\">").Append(E(actor)).Append("</span></header>");

        return html;
    }

    private static string Finish(StringBuilder html)
    {
        html.Append("<footer>Served over the LAN only. The bucket is ")
            .Append("reachability, not a backup: the master copy stays on the owner's drive.</footer>")
            .Append("</body></html>");

        return html.ToString();
    }

    private static void Notice(StringBuilder html, string notice, bool isError)
    {
        if (string.IsNullOrEmpty(notice))
            return;

        html.Append("<div class=\"notice ").Append(isError ? "bad" : "ok").Append("\">")
            .Append(E(notice)).Append("</div>");
    }

    /// <summary>
    /// ⚠️ A filename is text nobody here wrote. `&lt;script&gt;` in an object key is a stored XSS with
    /// the operator as the target, and the vault renders every key it holds.
    /// </summary>
    private static string E(string text) => WebUtility.HtmlEncode(text ?? string.Empty);

    /// <summary>For the one place a key goes INSIDE a JavaScript string (the confirm prompt).</summary>
    private static string JsSafe(string text)
        => (text ?? string.Empty).Replace("\\", "\\\\").Replace("'", "\\'").Replace("\r", "").Replace("\n", "");
}
