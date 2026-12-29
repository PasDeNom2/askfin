using System.Diagnostics;
using System.Net.Http;
using System.Text.Json;

namespace Jellyfin.Plugin.AskFin.Services;

/// <summary>What the settings page shows after a test.</summary>
public class AskTestResult
{
    public bool Ok { get; set; }

    /// <summary>The address that works, as it should be saved.</summary>
    public string Url { get; set; } = string.Empty;

    public AskProblem? Problem { get; set; }

    public string Account { get; set; } = string.Empty;

    public string Role { get; set; } = string.Empty;

    public long Milliseconds { get; set; }
}

/// <summary>Walks the whole way to Ask, one step at a time, and says where it stops and why.</summary>
public class AskTester
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(12);

    private readonly AskClient _ask;

    public AskTester(AskClient ask)
    {
        _ask = ask;
    }

    public async Task<AskTestResult> TestAsync(string? typed, string token, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(typed))
        {
            return Failed(string.Empty, new(AskProblem.Address, "Il manque l'adresse", "Le champ est vide.",
                "Colle l'adresse du site où tu traites les demandes."));
        }

        var candidates = AskAddress.Candidates(typed);
        if (candidates.Count == 0)
        {
            return Failed(typed.Trim(), new(AskProblem.Address, "Cette adresse n'est pas valable",
                $"« {typed.Trim()} » ne ressemble pas à l'adresse d'un site.",
                "Elle doit ressembler à https://ask.exemple.fr ou http://192.168.1.10:5000, sans espace."));
        }

        AskTestResult? first = null;
        foreach (var candidate in candidates)
        {
            var result = await TryAsync(candidate, token, ct).ConfigureAwait(false);

            // Ask was found: whatever comes next, the other spelling of the address will not do better.
            if (result.Ok || result.Problem!.Step == AskProblem.Account)
            {
                return result;
            }

            // The likeliest address explains the failure best, unless only the other one led somewhere.
            if (first == null || (first.Problem!.Step == AskProblem.Server && result.Problem.Step == AskProblem.Ask))
            {
                first = result;
            }
        }

        return first!;
    }

    private async Task<AskTestResult> TryAsync(Uri root, string token, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Patience);
        var clock = Stopwatch.StartNew();
        try
        {
            // The token is only shown to a server that has first proved to be Ask.
            (root, var problem) = await _ask.FindAsync(root, limit.Token).ConfigureAwait(false);
            if (problem != null)
            {
                return Failed(root.ToString(), problem);
            }

            var elapsed = clock.ElapsedMilliseconds;
            var me = await _ask.WhoAmIAsync(root, token, limit.Token).ConfigureAwait(false);
            return new AskTestResult
            {
                Ok = true, Url = Shown(root.ToString()), Account = Text(me, "display_name"), Role = Text(me, "role_label"), Milliseconds = elapsed
            };
        }
        catch (AskException ex) when (ex.Problem != null)
        {
            return Failed(root.ToString(), ex.Problem);
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return Failed(root.ToString(), AskProblem.From(ex, root));
        }
    }

    private static string Text(JsonElement me, string name) =>
        me.ValueKind == JsonValueKind.Object && me.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : string.Empty;

    private static string Shown(string url) => url.TrimEnd('/');

    private static AskTestResult Failed(string url, AskProblem problem) => new() { Url = Shown(url), Problem = problem };
}
