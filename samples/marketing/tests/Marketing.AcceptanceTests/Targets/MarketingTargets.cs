namespace Marketing.AcceptanceTests.Targets;

/// <summary>Where the acceptance tests run the sample.</summary>
public enum MarketingTargetKind
{
    /// <summary>An in-process Orleans test cluster; the default, used in CI.</summary>
    InProcess,

    /// <summary>The Aspire AppHost on the local machine.</summary>
    Aspire,

    /// <summary>The sample on a kind cluster, reached at <c>MARKETING_BASE_URL</c>.</summary>
    Kind,

    /// <summary>The sample on AKS, reached at <c>MARKETING_BASE_URL</c>.</summary>
    Aks,
}

/// <summary>Selects and starts the target named by the <c>MARKETING_TARGET</c> environment variable.</summary>
public static class MarketingTargets
{
    /// <summary>Environment variable selecting the target; defaults to <see cref="MarketingTargetKind.InProcess"/>.</summary>
    public const string TargetVariable = "MARKETING_TARGET";

    /// <summary>Environment variable with the base URL of a deployed sample (kind, AKS).</summary>
    public const string BaseUrlVariable = "MARKETING_BASE_URL";

    // Each target becomes available with the stage that makes the sample runnable there.
    private static readonly Dictionary<MarketingTargetKind, string> ArrivesWith = new()
    {
        [MarketingTargetKind.InProcess] = "PM-02 (stage 1)",
        [MarketingTargetKind.Aspire] = "PM-02 (stage 1)",
        [MarketingTargetKind.Kind] = "PM-06 (stage 5a)",
        [MarketingTargetKind.Aks] = "PM-07 (stage 5b)",
    };

    // Stages register their target factories here as they land.
    private static readonly Dictionary<MarketingTargetKind, Func<CancellationToken, Task<IMarketingTarget>>> Factories = new()
    {
        [MarketingTargetKind.InProcess] = InProcessTarget.StartAsync,
        [MarketingTargetKind.Aspire] = AspireTarget.StartAsync,
    };

    /// <summary>The target selected by <see cref="TargetVariable"/>.</summary>
    public static MarketingTargetKind Selected
    {
        get
        {
            var value = Environment.GetEnvironmentVariable(TargetVariable);
            if (string.IsNullOrEmpty(value))
            {
                return MarketingTargetKind.InProcess;
            }

            return Enum.TryParse<MarketingTargetKind>(value, ignoreCase: true, out var kind) && Enum.IsDefined(kind)
                ? kind
                : throw new InvalidOperationException(
                    $"{TargetVariable}='{value}' is not one of: {string.Join(", ", Enum.GetNames<MarketingTargetKind>())}.");
        }
    }

    /// <summary>Why <paramref name="kind"/> cannot run yet, or <see langword="null"/> when it can.</summary>
    public static string? UnavailableReason(MarketingTargetKind kind) =>
        Factories.ContainsKey(kind) ? null : $"The {kind} target arrives with {ArrivesWith[kind]}.";

    /// <summary>Starts <paramref name="kind"/>; check <see cref="UnavailableReason"/> first.</summary>
    public static Task<IMarketingTarget> StartAsync(MarketingTargetKind kind, CancellationToken cancellationToken) =>
        Factories.TryGetValue(kind, out var start)
            ? start(cancellationToken)
            : throw new NotSupportedException(UnavailableReason(kind));
}
