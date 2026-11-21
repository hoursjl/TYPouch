namespace TYPouch.Index.Everything.Ipc;

public enum EverythingIpcFailure { None, QuerySend, Rejected, ReplyTimeout, ProbeSend }

public readonly record struct EverythingIpcDiagnostic(EverythingIpcFailure Failure, int NativeError, int Attempt, long ElapsedMilliseconds);

public sealed class EverythingIpcException(EverythingIpcFailure failure, int nativeError = 0)
    : Exception($"Everything IPC {failure} (Win32 {nativeError}).")
{
    public EverythingIpcFailure Failure { get; } = failure;
    public int NativeError { get; } = nativeError;
    public bool Retryable => Failure is EverythingIpcFailure.Rejected or EverythingIpcFailure.ReplyTimeout
        || (Failure == EverythingIpcFailure.QuerySend && NativeError is 0 or 1400 or 1460);
}
