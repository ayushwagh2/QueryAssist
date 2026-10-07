namespace QueryAssist.Services;

public interface IAiAgentService
{
    Task<string> AnalyzeSpWithUsageAsync(string spText, int usageLevel, string relevantSchema, string extractedFilters, CancellationToken cancellationToken = default);
}
