using System.Globalization;
using System.Text.RegularExpressions;

namespace FastAsk.Services;

/// <summary>
/// Tracks settled Gemini weekly quota deltas and converts them to TL cost using the same
/// post-turn confirmation polling and dynamic precision formatting as SpendHud and QuotaHud.
/// Never modifies any AntigravityMods files.
/// </summary>
internal sealed class QuotaMetricsService
{
    const bool IsLogEnabled = true;
    const int PostLlmSettleMs = 1400;
    const int ConfirmIntervalMs = 2000;
    const int ConfirmMaxChecks = 10;
    const int SignificantDigits = 4;
    const double Epsilon = 1e-7;

    static readonly CultureInfo TurkishCulture = CultureInfo.GetCultureInfo("tr-TR");

    readonly AntigravityClient _client;
    readonly double _monthlyPriceTL;
    readonly object _stateLock = new();
    double? _lastSettledGeminiWeekPct;
    int _inFlightTurns;

    /// <summary>Creates a metrics tracker bound to the shared Antigravity client.</summary>
    /// <param name="client">Shared API client.</param>
    public QuotaMetricsService(AntigravityClient client)
    {
        _client = client;
        _monthlyPriceTL = LoadMonthlyPriceReadOnly();
    }

    /// <summary>Detects whether a model label belongs to Gemini, Claude, or another family.</summary>
    /// <param name="modelLabel">Model name or label.</param>
    /// <returns>Family identifier string.</returns>
    public static string DetectFamily(string? modelLabel)
    {
        string text = modelLabel ?? string.Empty;
        if (Regex.IsMatch(text, "claude|sonnet|opus|haiku", RegexOptions.IgnoreCase))
            return "Claude";
        if (Regex.IsMatch(text, "gemini|neon|carbon|helium|hydrogen|orchestrator|flash|pro", RegexOptions.IgnoreCase))
            return "Gemini";
        return "Other";
    }

    /// <summary>Records the start of a turn and captures a clean pre-turn weekly quota baseline.</summary>
    /// <param name="family">Model family for the turn.</param>
    /// <param name="cancellationToken">Cancels the baseline fetch.</param>
    /// <returns>The baseline remaining weekly percentage, or null when unavailable.</returns>
    public async Task<double?> BeginTurnAsync(string family, CancellationToken cancellationToken = default)
    {
        if (family != "Gemini")
            return null;

        int activeNow;
        lock (_stateLock)
        {
            _inFlightTurns++;
            activeNow = _inFlightTurns;
        }

        // Only query a fresh baseline when no other turn is actively holding pre-authorization quota.
        if (activeNow == 1)
        {
            try
            {
                var reading = await _client.GetWeeklyQuotaRemainingPctAsync(family, cancellationToken);
                if (reading is not null)
                {
                    lock (_stateLock)
                        _lastSettledGeminiWeekPct = reading.RemainingPct;
                    return reading.RemainingPct;
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                Log($"Quota baseline fetch failed; err={ex.Message}", isRun: IsLogEnabled);
            }
        }

        lock (_stateLock)
            return _lastSettledGeminiWeekPct;
    }

    /// <summary>Marks a turn as ended and polls up to 10 times every 2s to capture the settled weekly delta.</summary>
    /// <param name="family">Model family for the turn.</param>
    /// <param name="baselineRemainingPct">Baseline percentage captured before the turn.</param>
    /// <param name="onDelta">Callback invoked whenever a settled positive delta is observed.</param>
    /// <param name="cancellationToken">Cancels waiting and polling.</param>
    public async Task ObserveSettledDeltaAsync(
        string family,
        double? baselineRemainingPct,
        Action<TurnQuotaDelta> onDelta,
        CancellationToken cancellationToken = default)
    {
        if (family != "Gemini")
            return;

        bool isParallel;
        lock (_stateLock)
        {
            isParallel = _inFlightTurns > 1;
            _inFlightTurns = Math.Max(0, _inFlightTurns - 1);
        }

        double? baseline = baselineRemainingPct;
        if (baseline is null)
        {
            lock (_stateLock)
                baseline = _lastSettledGeminiWeekPct;
        }
        if (baseline is null)
            return;

        try
        {
            await Task.Delay(PostLlmSettleMs, cancellationToken);
            double lastReportedDrop = 0;

            for (int check = 0; check < ConfirmMaxChecks; check++)
            {
                var reading = await _client.GetWeeklyQuotaRemainingPctAsync(family, cancellationToken);
                if (reading is not null)
                {
                    double drop = baseline.Value - reading.RemainingPct;
                    if (drop > Epsilon)
                    {
                        double attributedDrop = isParallel ? drop / 2.0 : drop;
                        double costTL = CalculateTL(attributedDrop);
                        lock (_stateLock)
                            _lastSettledGeminiWeekPct = reading.RemainingPct;

                        if (Math.Abs(attributedDrop - lastReportedDrop) > Epsilon)
                        {
                            lastReportedDrop = attributedDrop;
                            onDelta(new TurnQuotaDelta(attributedDrop, costTL, isParallel));
                        }
                    }
                    else if (reading.RemainingPct > baseline.Value + Epsilon)
                    {
                        // Rolling window refilled slightly while idle.
                        baseline = reading.RemainingPct;
                        lock (_stateLock)
                            _lastSettledGeminiWeekPct = reading.RemainingPct;
                    }
                }

                if (check < ConfirmMaxChecks - 1)
                    await Task.Delay(ConfirmIntervalMs, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log($"Quota settle polling ended with error; err={ex.Message}", isRun: IsLogEnabled);
        }
    }

    /// <summary>Decrements the active turn counter if a turn fails before completion polling.</summary>
    /// <param name="family">Model family for the turn.</param>
    public void EndTurnWithoutPolling(string family)
    {
        if (family != "Gemini")
            return;
        lock (_stateLock)
            _inFlightTurns = Math.Max(0, _inFlightTurns - 1);
    }

    /// <summary>Converts a weekly quota drop percentage to TL using the SpendHud formula.</summary>
    /// <param name="weekDropPct">Weekly quota reduction percentage.</param>
    /// <returns>Estimated TL cost.</returns>
    public double CalculateTL(double weekDropPct) => _monthlyPriceTL * (7.0 / 30.0) * (Math.Max(0, weekDropPct) / 100.0);

    /// <summary>Formats a TL cost value using dynamic 4-significant-digit precision.</summary>
    public static string FormatTL(double value, bool isApprox = false) =>
        $"{(isApprox ? "~" : string.Empty)}₺{FormatDynamic(value, SignificantDigits)}";

    /// <summary>Formats a weekly quota drop percentage using dynamic 4-significant-digit precision.</summary>
    public static string FormatWeeklyPct(double value, bool isApprox = false) =>
        $"{(isApprox ? "~" : string.Empty)}hf %{FormatDynamic(value, SignificantDigits)}";

    /// <summary>Formats context tokens as compact k values against the model limit.</summary>
    public static string FormatContext(long inputTokens, long cacheReadTokens, int contextLimit)
    {
        long total = inputTokens + cacheReadTokens;
        if (total <= 0)
            return string.Empty;
        return $"{FormatK(total)}/{FormatK(contextLimit > 0 ? contextLimit : DefaultContextLimit)}";
    }

    /// <summary>Formats a local arrival timestamp as yyyy.MM.dd HH.mm.ss.</summary>
    public static string FormatTimestamp(DateTimeOffset timestamp) =>
        timestamp.ToLocalTime().ToString("yyyy.MM.dd HH.mm.ss", CultureInfo.InvariantCulture);

    static string FormatK(long tokens)
    {
        if (tokens < 1000)
            return tokens.ToString(CultureInfo.InvariantCulture);
        double k = tokens / 1000.0;
        return k >= 100 ? $"{Math.Round(k):0}k" : $"{k.ToString("0.0", TurkishCulture)}k";
    }

    static string FormatDynamic(double raw, int sigDigits)
    {
        double n = Math.Abs(raw);
        if (n <= 0)
            return "0";

        int intDigits = n >= 1 ? (int)Math.Floor(Math.Log10(n)) + 1 : 0;
        int decimals = Math.Max(0, sigDigits - intDigits);
        double rounded = Math.Round(n, decimals);
        if (rounded >= 1)
        {
            int nextIntDigits = (int)Math.Floor(Math.Log10(rounded)) + 1;
            if (nextIntDigits != intDigits)
            {
                intDigits = nextIntDigits;
                decimals = Math.Max(0, sigDigits - intDigits);
                rounded = Math.Round(n, decimals);
            }
        }
        return rounded.ToString($"F{decimals}", TurkishCulture);
    }

    static double LoadMonthlyPriceReadOnly()
    {
        try
        {
            if (File.Exists(SpendHudMonthlyPricePath))
            {
                string firstLine = File.ReadLines(SpendHudMonthlyPricePath).FirstOrDefault()?.Trim() ?? string.Empty;
                string digits = Regex.Replace(firstLine, @"[^\d]", string.Empty);
                if (double.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out double price) && price > 0)
                    return price;
            }
        }
        catch
        {
        }
        return DefaultMonthlyPriceTL;
    }
}
