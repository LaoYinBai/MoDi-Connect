using System;
using System.Threading;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using MoDi.Sessions;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace MoDi.Desktop.Platform.Notifications;

/// <summary>Window-independent OS notification submission. No custom sound, connection or retry authority.
/// Submitted is not delivery-confirmed; OS policy/late failures remain observable separately.</summary>
public sealed class WindowsRecoveryNotificationSink(RecoveryTarget target, Action<string, Action<string>>? submit = null)
{
    public const string AppUserModelId = "MoDi.Connect.Desktop";
    private readonly object _gate = new();
    private bool _claimed;
    private Exception? _submissionFailure;
    private string? _lastFailureCode;
    public string? LastFailureCode => Volatile.Read(ref _lastFailureCode);
    public bool DeliveryConfirmed => false;

    public void NotifyExhausted(RecoveryTarget actual)
    {
        if (actual != target) throw new ArgumentException("Notification belongs to another recovery scope");
        lock (_gate)
        {
            if (_claimed) { if (_submissionFailure != null) throw _submissionFailure; return; }
            _claimed = true;
            var identity = target.Session.Value + ":" + target.Business.Value.ToString("N") + ":" +
                target.Generation.Value.ToString(CultureInfo.InvariantCulture) + ":" + target.Provider.Value;
            var tag = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..16];
            void Failed(string code) => Volatile.Write(ref _lastFailureCode, code);
            try { (submit ?? SubmitNative)(tag, Failed); }
            catch (Exception error) { _submissionFailure = error; Failed("NOTIFICATION_SUBMISSION_FAILED"); throw; }
        }
    }
    private static void SubmitNative(string tag, Action<string> failed)
    {
        // Requires the installed Start-menu shortcut to carry the same AUMID. No new shortcut is
        // created by this adapter, and unavailable OS registration/policy is not silently bypassed.
        var notifier = ToastNotificationManager.CreateToastNotifier(AppUserModelId);
        if (notifier.Setting != NotificationSetting.Enabled)
            throw new UnauthorizedAccessException("System notifications are disabled or unavailable");
        var xml = new XmlDocument();
        xml.LoadXml("<toast><visual><binding template=\"ToastGeneric\"><text>墨堤</text>" +
            "<text>连接重试 5 次仍未成功，请检查设备与链路后手动重试。</text>" +
            "</binding></visual><audio silent=\"true\"/></toast>");
        var toast = new ToastNotification(xml) { Tag = tag, Group = "recovery" };
        toast.Failed += (_, error) => failed("WIN_TOAST_FAILED_" + error.ErrorCode.HResult.ToString("X8", CultureInfo.InvariantCulture));
        notifier.Show(toast);
    }
}
