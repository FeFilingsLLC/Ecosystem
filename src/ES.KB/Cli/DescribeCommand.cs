using ES.KB.Media;
using ES.KB.Options;

namespace ES.KB.Cli;

/// <summary>
/// `dotnet ES.KB.dll describe [--limit N] [--all]`
///
/// The retry the description pipeline is built on: find every image whose description is missing
/// or stale, and try to write it. It runs on a timer, and by hand when someone does not want to
/// wait for one.
///
/// The exit code is why this is a systemd unit rather than a background loop inside the web
/// service: ZERO only when nothing is owed any more, non-zero when an attempt was made and
/// failed. A timer that stays green while describing nothing is the failure mode being avoided —
/// the images would stay invisible and no surface anywhere would say so.
/// </summary>
public static class DescribeCommand
{
    public static async Task<int> RunAsync(string[] args, IServiceProvider services)
    {
        var limit = 3;
        var all = false;

        for (var i = 1; i < args.Length; i++)
        {
            if (args[i] == "--all") { all = true; continue; }
            if (args[i] == "--limit" && i + 1 < args.Length
                && int.TryParse(args[i + 1], out var parsed))
            {
                limit = parsed;
                i++;
            }
        }
        if (all) limit = int.MaxValue;

        var options = services.GetRequiredService<KbOptions>();
        var sweep = services.GetRequiredService<KbDescriptionSweep>();
        var vision = services.GetRequiredService<KbVisionDescriber>();

        var choice = await vision.ChooseAsync();

        // The reason, not just the id: "nothing has declared vision" and "named in the unit" look
        // identical as a bare GUID, and they need opposite responses from whoever reads this.
        Console.WriteLine($"describing images under {options.Root} with connection "
                        + $"'{choice.Id}' — {choice.Reason} (limit {limit})");

        var result = await sweep.RunAsync(limit);

        Console.WriteLine($"{result.Images} image(s); {result.Owed} owed, {result.Attempted} attempted, "
                        + $"{result.Described} described, {result.Failed} failed");
        foreach (var note in result.Notes)
            Console.WriteLine("  " + note);

        return result.Failed > 0 ? 1 : 0;
    }
}
