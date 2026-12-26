namespace OhMyHyperConnect.Core.Cloud;

public enum CloudRecordingKind { Recorder, PhoneCall, Fm, App }

/// <summary>录音开始时间取自标题或由手机文件时间和时长推算。来源仅保留可识别的应用名。</summary>
public sealed record CloudRecordingInfo(CloudRecordingKind Kind, DateTimeOffset? RecordedAt,
    string? Source, long? DurationSeconds, bool IsDurationEstimated)
{
    public string KindName => NameOf(Kind);

    public static string NameOf(CloudRecordingKind kind) => kind switch
    {
        CloudRecordingKind.PhoneCall => "通话录音",
        CloudRecordingKind.Fm => "FM 录音",
        CloudRecordingKind.App => "应用录音",
        _ => "录音机"
    };
}
