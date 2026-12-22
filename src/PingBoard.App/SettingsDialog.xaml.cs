using Microsoft.UI.Xaml.Controls;
using PingBoard.App.ViewModels;
using PingBoard.Core;

namespace PingBoard.App;

/// <summary>Edits the global <c>[Settings]</c> block and the <c>[Alerts]</c> block.</summary>
public sealed partial class SettingsDialog : ContentDialog
{
    private readonly MainViewModel? _vm;

    public SettingsDialog(Settings current, AlertSettings alerts, MainViewModel? vm = null)
    {
        InitializeComponent();

        _vm = vm;

        IntervalBox.Value = current.IntervalMs;
        TimeoutBox.Value = current.TimeoutMs;
        MaxConcurrentBox.Value = current.MaxConcurrent;
        PayloadBox.Value = current.PayloadBytes;
        TtlBox.Value = current.Ttl;
        WindowBox.Value = current.RollingWindow;
        DnsTtlBox.Value = current.DnsCacheSeconds;
        ReresolveBox.Value = current.FailuresBeforeReresolve;
        FailuresBox.Value = current.FailuresBeforeDown;
        SettleBox.Value = current.ResumeSettleMs;

        DegradedLatencyBox.Value = current.DegradedLatencyMs;
        DegradedLossBox.Value = current.DegradedLossPercent;
        DegradedSamplesBox.Value = current.DegradedSamples;
        CertWarnBox.Value = current.CertWarnDays;
        CertCheckBox.Value = current.CertCheckHours;

        PreferIPv4Check.IsChecked = current.PreferIPv4;
        ShowEvents(current.DesktopEvents, desktop: true);
        LogCheck.IsChecked = current.LogEnabled;
        OutageLogCheck.IsChecked = current.OutageLogEnabled;
        LogPathBox.Text = current.LogPath;

        LoadAlerts(alerts);

        PrimaryButtonClick += (_, args) =>
        {
            // Validate switches off a sink with nowhere to send. Doing that to a box the user has
            // just ticked, and closing as if all were well, leaves them believing they are covered.
            if (AlertSettings.WhyUnusable(WebhookCheck.IsChecked == true, WebhookUrlBox.Text,
                    EmailCheck.IsChecked == true, SmtpHostBox.Text, EmailFromBox.Text, EmailToBox.Text,
                    WeeklyCheck.IsChecked == true) is { } why)
            {
                args.Cancel = true;
                AlertsExpander.IsExpanded = true;
                AlertsExpander.StartBringIntoView();
                ErrorBar.Message = why;
                ErrorBar.IsOpen = true;
                return;
            }

            Result = Build(current);
            AlertResult = BuildAlerts(alerts);
        };
    }

    /// <summary>Populated on Apply; null if the user cancelled.</summary>
    public Settings? Result { get; private set; }

    /// <summary>Alert settings as edited. Null if the user cancelled.</summary>
    public AlertSettings? AlertResult { get; private set; }

    private void LoadAlerts(AlertSettings alerts)
    {
        WebhookCheck.IsChecked = alerts.WebhookEnabled;
        WebhookUrlBox.Text = alerts.WebhookUrl;

        // Decrypted for editing, never shown as ciphertext: a field holding "dpapi:AQAAA…" looks
        // like corruption and invites the user to clear it.
        WebhookAuthBox.Password = ProtectedValue.Unprotect(alerts.WebhookAuthorization);

        EmailCheck.IsChecked = alerts.EmailEnabled;
        SmtpHostBox.Text = alerts.SmtpHost;
        SmtpPortBox.Value = alerts.SmtpPort;
        StartTlsCheck.IsChecked = alerts.SmtpUseStartTls;
        SmtpUserBox.Text = alerts.SmtpUser;
        SmtpPasswordBox.Password = ProtectedValue.Unprotect(alerts.SmtpPassword);
        EmailFromBox.Text = alerts.EmailFrom;
        EmailToBox.Text = alerts.EmailTo;

        MinIntervalBox.Value = alerts.MinIntervalSeconds;

        WeeklyCheck.IsChecked = alerts.WeeklySummary;
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        foreach (var day in WeekDays) WeeklyDayBox.Items.Add(culture.DateTimeFormat.GetDayName(day));
        WeeklyDayBox.SelectedIndex = Array.IndexOf(WeekDays, alerts.WeeklySummaryDay);
        for (var hour = 0; hour < 24; hour++) WeeklyHourBox.Items.Add(new TimeOnly(hour, 0).ToString("t", culture));
        WeeklyHourBox.SelectedIndex = alerts.WeeklySummaryHour;
        ShowEvents(alerts.Events, desktop: false);
    }

    private static readonly DayOfWeek[] WeekDays =
    [
        DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday,
        DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday,
    ];

    /// <summary>The notification grid's rows: each event with its desktop and webhook/email box.</summary>
    private (NotifyEvents Event, CheckBox Desktop, CheckBox Remote)[] EventRows =>
    [
        (NotifyEvents.Down, DesktopDownCheck, RemoteDownCheck),
        (NotifyEvents.Recovered, DesktopRecoveredCheck, RemoteRecoveredCheck),
        (NotifyEvents.Degraded, DesktopDegradedCheck, RemoteDegradedCheck),
        (NotifyEvents.Normal, DesktopNormalCheck, RemoteNormalCheck),
        (NotifyEvents.Certificate, DesktopCertificateCheck, RemoteCertificateCheck),
    ];

    private void ShowEvents(NotifyEvents events, bool desktop)
    {
        foreach (var (e, d, r) in EventRows)
            (desktop ? d : r).IsChecked = (events & e) != 0;
    }

    private NotifyEvents ReadEvents(bool desktop)
    {
        var events = NotifyEvents.None;
        foreach (var (e, d, r) in EventRows)
            if ((desktop ? d : r).IsChecked == true) events |= e;
        return events;
    }

    private AlertSettings BuildAlerts(AlertSettings current)
    {
        var alerts = current.Clone();

        alerts.WebhookEnabled = WebhookCheck.IsChecked == true;
        alerts.WebhookUrl = WebhookUrlBox.Text.Trim();
        alerts.WebhookAuthorization = ProtectedValue.Protect(WebhookAuthBox.Password);

        alerts.EmailEnabled = EmailCheck.IsChecked == true;
        alerts.SmtpHost = SmtpHostBox.Text.Trim();
        alerts.SmtpPort = Read(SmtpPortBox, current.SmtpPort);
        alerts.SmtpUseStartTls = StartTlsCheck.IsChecked == true;
        alerts.SmtpUser = SmtpUserBox.Text.Trim();
        alerts.SmtpPassword = ProtectedValue.Protect(SmtpPasswordBox.Password);
        alerts.EmailFrom = EmailFromBox.Text.Trim();
        alerts.EmailTo = EmailToBox.Text.Trim();

        alerts.MinIntervalSeconds = Read(MinIntervalBox, current.MinIntervalSeconds);
        alerts.Events = ReadEvents(desktop: false);
        alerts.WeeklySummary = WeeklyCheck.IsChecked == true;
        alerts.WeeklySummaryDay = WeekDays[Math.Max(0, WeeklyDayBox.SelectedIndex)];
        alerts.WeeklySummaryHour = Math.Max(0, WeeklyHourBox.SelectedIndex);

        // Validate clamps the numbers and switches off any sink with nowhere to send, which is the
        // failure mode worth catching here: enabled, misconfigured, and silent.
        alerts.Validate();
        return alerts;
    }

    /// <summary>
    /// Sends one alert with the settings as currently typed, without saving them.
    /// <para>
    /// The only way to find out whether an SMTP server will actually accept these credentials is
    /// to try. Discovering it does not at the moment something breaks is the worst possible time.
    /// </para>
    /// </summary>
    private void OnSendTestAlert(object sender, Microsoft.UI.Xaml.RoutedEventArgs e) =>
        SendNow(TestAlertButton, TestAlertResult, (vm, alerts) => vm.SendTestAlertAsync(alerts, CancellationToken.None));

    private void OnSendSummary(object sender, Microsoft.UI.Xaml.RoutedEventArgs e) =>
        SendNow(WeeklyNowButton, WeeklyResult, (vm, alerts) => vm.SendSummaryNowAsync(alerts, CancellationToken.None));

    private async void SendNow(Button button, TextBlock result, Func<MainViewModel, AlertSettings, Task<string?>> send)
    {
        if (_vm is null) return;

        button.IsEnabled = false;
        result.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
        result.Text = "Sending…";

        try
        {
            var alerts = BuildAlerts(new AlertSettings());
            var error = await send(_vm, alerts).ConfigureAwait(true);

            result.Text = error is null
                ? alerts is { WebhookEnabled: true, EmailEnabled: true } ? "Sent by webhook and email."
                    : alerts.EmailEnabled ? "Sent by email." : "Sent by webhook."
                : "Failed — " + error;

            // Below the fold otherwise, and the button would seem to have done nothing.
            result.UpdateLayout();
            result.StartBringIntoView();
        }
        catch (Exception ex)
        {
            // An async void handler that throws takes the process with it.
            CrashLog.Write(ex);
            result.Text = "Failed — " + ex.Message;
        }
        finally
        {
            button.IsEnabled = true;
        }
    }

    private Settings Build(Settings current)
    {
        var settings = current.Clone();

        settings.IntervalMs = Read(IntervalBox, current.IntervalMs);
        settings.TimeoutMs = Read(TimeoutBox, current.TimeoutMs);
        settings.MaxConcurrent = Read(MaxConcurrentBox, current.MaxConcurrent);
        settings.PayloadBytes = Read(PayloadBox, current.PayloadBytes);
        settings.Ttl = Read(TtlBox, current.Ttl);
        settings.RollingWindow = Read(WindowBox, current.RollingWindow);
        settings.DnsCacheSeconds = Read(DnsTtlBox, current.DnsCacheSeconds);
        settings.FailuresBeforeReresolve = Read(ReresolveBox, current.FailuresBeforeReresolve);
        settings.FailuresBeforeDown = Read(FailuresBox, current.FailuresBeforeDown);
        settings.ResumeSettleMs = Read(SettleBox, current.ResumeSettleMs);

        settings.DegradedLatencyMs = Read(DegradedLatencyBox, current.DegradedLatencyMs);
        settings.DegradedLossPercent = ReadDouble(DegradedLossBox, current.DegradedLossPercent);
        settings.DegradedSamples = Read(DegradedSamplesBox, current.DegradedSamples);
        settings.CertWarnDays = Read(CertWarnBox, current.CertWarnDays);
        settings.CertCheckHours = Read(CertCheckBox, current.CertCheckHours);

        settings.PreferIPv4 = PreferIPv4Check.IsChecked == true;
        settings.DesktopEvents = ReadEvents(desktop: true);
        settings.LogEnabled = LogCheck.IsChecked == true;
        settings.OutageLogEnabled = OutageLogCheck.IsChecked == true;

        var logPath = LogPathBox.Text.Trim();
        settings.LogPath = logPath.Length > 0 ? logPath : current.LogPath;

        // Clamping happens in the view model via Settings.Validate, which is also what protects a
        // hand-edited config file.
        return settings;
    }

    private static int Read(NumberBox box, int fallback) =>
        double.IsNaN(box.Value) ? fallback : (int)box.Value;

    /// <summary>
    /// As <see cref="Read(NumberBox, int)"/>, but keeps the fraction. The loss threshold is the one
    /// setting here where half a percent is a meaningful distinction.
    /// </summary>
    private static double ReadDouble(NumberBox box, double fallback) =>
        double.IsNaN(box.Value) ? fallback : box.Value;
}
