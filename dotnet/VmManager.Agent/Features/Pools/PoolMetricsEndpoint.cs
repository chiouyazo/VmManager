using System.Globalization;
using System.Text;

namespace VmManager.Agent.Features.Pools;

public static class PoolMetricsEndpoint
{
    /// <summary>Maps <c>/metrics/pools</c>, Prometheus gauges and counters for the warm pools.</summary>
    public static IEndpointRouteBuilder MapPoolMetrics(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        endpoints
            .MapGet(
                "/metrics/pools",
                (PoolService pools) =>
                {
                    List<PoolMetrics> all = pools
                        .List()
                        .Select(p => pools.GetMetrics(p.Id))
                        .ToList();
                    return Results.Text(Render(all), "text/plain; version=0.0.4; charset=utf-8");
                }
            )
            .RequireAuthorization(Permission.PoolManage);

        return endpoints;
    }

    public static string Render(IReadOnlyCollection<PoolMetrics> metrics)
    {
        ArgumentNullException.ThrowIfNull(metrics);
        StringBuilder sb = new StringBuilder();

        Gauge(sb, "vmmanager_pool_target", "Target number of ready VMs", metrics, m => m.Target);
        Gauge(sb, "vmmanager_pool_ready", "VMs ready to be claimed", metrics, m => m.Ready);
        Gauge(sb, "vmmanager_pool_warming", "VMs being prepared", metrics, m => m.Warming);
        Gauge(
            sb,
            "vmmanager_pool_claimed",
            "VMs claimed from the pool and still existing",
            metrics,
            m => m.Claimed
        );
        Counter(sb, "vmmanager_pool_claims_total", "Claims served", metrics, m => m.TotalClaims);
        Counter(
            sb,
            "vmmanager_pool_claims_timed_out_total",
            "Claims that found no VM in time",
            metrics,
            m => m.ClaimsTimedOut
        );
        Counter(
            sb,
            "vmmanager_pool_warm_failures_total",
            "Failed warm-up attempts",
            metrics,
            m => m.WarmFailures
        );
        Gauge(
            sb,
            "vmmanager_pool_claim_wait_milliseconds_average",
            "Average wait of a claim",
            metrics,
            m => m.AverageWaitMs
        );
        Gauge(
            sb,
            "vmmanager_pool_warm_seconds_average",
            "Average time to prepare a VM",
            metrics,
            m => m.AverageWarmSeconds
        );
        return sb.ToString();
    }

    private static void Gauge(
        StringBuilder sb,
        string name,
        string help,
        IEnumerable<PoolMetrics> metrics,
        Func<PoolMetrics, double> value
    ) => Write(sb, name, "gauge", help, metrics, value);

    private static void Counter(
        StringBuilder sb,
        string name,
        string help,
        IEnumerable<PoolMetrics> metrics,
        Func<PoolMetrics, double> value
    ) => Write(sb, name, "counter", help, metrics, value);

    private static void Write(
        StringBuilder sb,
        string name,
        string type,
        string help,
        IEnumerable<PoolMetrics> metrics,
        Func<PoolMetrics, double> value
    )
    {
        sb.Append("# HELP ").Append(name).Append(' ').AppendLine(help);
        sb.Append("# TYPE ").Append(name).Append(' ').AppendLine(type);
        foreach (PoolMetrics m in metrics)
        {
            sb.Append(name)
                .Append("{pool=\"")
                .Append(VmManager.Agent.Endpoints.PrometheusText.Escape(m.PoolId))
                .Append("\"} ")
                .AppendLine(value(m).ToString("0.####", CultureInfo.InvariantCulture));
        }
    }
}
