using ES.KB.Options;
using ES.KB.Repo;

namespace ES.KB.Cli;

/// <summary>
/// `dotnet ES.KB.dll index ...` — the indexer, running as a plain command instead of
/// a web request.
///
/// It exists so the C# unit can take over the job the Python tooling still does
/// (kb-reindex.timer runs kb_index.py --changed on a schedule). The flags deliberately
/// mirror kb_index.py's, so an existing timer or cron entry can be repointed at this
/// binary without anyone having to relearn it:
///
///   index                  full rebuild (preserves the recorded embed mode)
///   index --changed        refresh only the documents that differ from the index
///   index --path REL       refresh one document (or drop it if the file is gone)
///   index --embed          force vectors on   (a full rebuild)
///   index --no-embed       force keyword only (a full rebuild)
///
/// Exit code is 0 on success and 1 on failure, so a timer can actually notice.
/// </summary>
public static class IndexCommand
{
    public static async Task<int> RunAsync(string[] args, IServiceProvider services)
    {
        var options = services.GetRequiredService<KbOptions>();
        var indexer = services.GetRequiredService<KbIndexer>();

        bool? embedOverride = null;
        foreach (var a in args)
        {
            if (a is "--embed") embedOverride = true;
            else if (a is "--no-embed") embedOverride = false;
        }

        // --path REL : one document
        var pathAt = Array.IndexOf(args, "--path");
        if (pathAt >= 0)
        {
            if (pathAt + 1 >= args.Length)
            {
                Console.Error.WriteLine("index --path needs a relative path");
                return 1;
            }
            var rel = args[pathAt + 1];
            var one = await indexer.ReindexPathAsync(rel);
            Console.WriteLine(one.Ok
                ? $"{rel}: {one.Detail}"
                : $"{rel}: FAILED - {one.Detail}");
            return one.Ok ? 0 : 1;
        }

        // --changed : the cheap sweep, the mode a timer should use
        if (args.Contains("--changed"))
        {
            var (changed, removed) = await indexer.ReindexChangedAsync();
            if (changed.Count == 0 && removed.Count == 0)
            {
                Console.WriteLine("index already current");
                return 0;
            }
            Console.WriteLine($"changed {changed.Count} / removed {removed.Count}");
            foreach (var rel in changed) Console.WriteLine($"  updated {rel}");
            foreach (var rel in removed) Console.WriteLine($"  dropped {rel}");
            return 0;
        }

        // default: full rebuild
        var result = await indexer.RebuildAsync(embedOverride);
        if (!result.Ok)
        {
            Console.Error.WriteLine($"index build FAILED - {result.Detail}");
            return 1;
        }
        Console.WriteLine(result.Detail);
        if (result.Embedded)
            Console.WriteLine($"  embed model preserved: {result.EmbedModel}");
        else if (embedOverride is null && result.EmbedModel.Length == 0)
            Console.WriteLine("  keyword index only (pass --embed for semantic search)");
        return 0;
    }
}
