namespace Nexo.Core.Contracts.Common;

public sealed record OperationProgress(
    string Stage,
    long Completed,
    long? Total,
    string? Message = null)
{
    public double? Ratio => Total is > 0 ? Math.Clamp((double)Completed / Total.Value, 0d, 1d) : null;
}

// This notification runs on file workers. Observers accumulate bytes without
// posting a dispatcher callback for every buffer read.
internal interface ITransferProgress : IProgress<OperationProgress>
{
    void Received(long count);
}

public sealed record ActionResult(bool Success, string? Message = null, string? ErrorCode = null)
{
    public static ActionResult Ok(string? message = null) => new(true, message);
    public static ActionResult Fail(string message, string? code = null) => new(false, message, code);
}
