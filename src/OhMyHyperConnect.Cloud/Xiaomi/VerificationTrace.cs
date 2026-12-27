using System.Diagnostics.Tracing;
using OhMyHyperConnect.Core.Cloud;

namespace OhMyHyperConnect.Cloud;

internal enum VerificationOperation { SendCode, SubmitCode, History }
internal enum VerificationStage
{
    Session, Challenge, ChallengeStatus, Nonce, SigningZone, CreateRequest,
    SendRequest, Response, ResponseAccount, ResponseStatus, ResponseScope,
    Ticket, WrappedKey, IV, AdditionalData, UnwrapKey, Authenticate, Payload,
    GrantAccount, GrantScope, KeyList, Version, AppKey, Continuation, PageCount, Publish
}
internal enum VerificationOutcome { Success, Rejected, InvalidData, InvalidFormat, Cryptography, Canceled, Network, Failed }

// 仅保留本次操作所在阶段。事件参数由封闭枚举生成，不接收应答、凭据或异常文本。
internal sealed class VerificationTrace(CloudService service, VerificationOperation operation)
{
    internal VerificationOperation Operation { get; set; } = operation;
    internal VerificationStage Stage { get; set; }

    internal void Report(VerificationOutcome outcome)
    {
        if (Events.Log.IsEnabled())
            Events.Log.Result($"service={service} operation={Operation} stage={Stage} result={outcome}");
    }

    [EventSource(Name = "OhMyHyperConnect-CloudVerification")]
    private sealed class Events : EventSource
    {
        internal static readonly Events Log = new();

        [Event(1, Level = EventLevel.Informational)]
        public void Result(string message) => WriteEvent(1, message);
    }
}
