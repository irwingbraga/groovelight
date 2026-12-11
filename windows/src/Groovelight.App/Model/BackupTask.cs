using System.Diagnostics;
using System.Security;

namespace Groovelight.Model;

/// <summary>
/// Backups while Groovelight is closed (the Mac's launch agent): a Task Scheduler task of the user's that opens Groovelight
/// hidden with <c>--scheduled-backup</c> each hour of the night window (02:10 to 05:10). Groovelight backs up when one is
/// due and quits; when it is open already, the running app gets the request. A night the PC was off or asleep runs as soon
/// as it is on again.
/// </summary>
public static class BackupTask
{
    public const string Name = "Groovelight Backup";
    public const string Argument = "--scheduled-backup";

    /// <summary>Whether the task is there (the setting shows it as it is, also after a change in Task Scheduler).</summary>
    public static bool Exists => OperatingSystem.IsWindows() && Run("/Query", "/TN", Name) == 0;

    /// <summary>Adds (or replaces) the task for this app. Throws why it could not.</summary>
    public static void Register(string app)
    {
        var xml = Path.Combine(Path.GetTempPath(), $"groovelight-task-{Guid.NewGuid():N}.xml");
        try
        {
            File.WriteAllText(xml, Definition(app), System.Text.Encoding.Unicode);
            var code = Run("/Create", "/F", "/TN", Name, "/XML", xml);
            if (code != 0) throw new IOException($"Task Scheduler refused the task (error {code}).");
        }
        finally
        {
            try { File.Delete(xml); } catch (IOException) { }
        }
    }

    public static void Remove()
    {
        if (OperatingSystem.IsWindows()) Run("/Delete", "/F", "/TN", Name);
    }

    /// <summary>
    /// The task: as the user, only while they are signed in (the app needs their session), hidden, on battery too, started
    /// late when the PC was off at the time, never two at once, and with no time limit (the first music copy takes hours).
    /// </summary>
    private static string Definition(string app)
    {
        var user = SecurityElement.Escape(System.Security.Principal.WindowsIdentity.GetCurrent().Name);
        var command = SecurityElement.Escape(app);
        var folder = SecurityElement.Escape(Path.GetDirectoryName(app) ?? "");
        var start = DateTime.Today.AddHours(2).AddMinutes(10).ToString("yyyy-MM-dd'T'HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Author>Groovelight</Author>
                <Description>Backs up the Groovelight library at night when a backup is due (Settings, Backup).</Description>
              </RegistrationInfo>
              <Triggers>
                <CalendarTrigger>
                  <StartBoundary>{start}</StartBoundary>
                  <Repetition><Interval>PT1H</Interval><Duration>PT3H5M</Duration><StopAtDurationEnd>false</StopAtDurationEnd></Repetition>
                  <ScheduleByDay><DaysInterval>1</DaysInterval></ScheduleByDay>
                  <Enabled>true</Enabled>
                </CalendarTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>{user}</UserId>
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>LeastPrivilege</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <StartWhenAvailable>true</StartWhenAvailable>
                <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
                <IdleSettings><StopOnIdleEnd>false</StopOnIdleEnd><RestartOnIdle>false</RestartOnIdle></IdleSettings>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <Hidden>false</Hidden>
                <WakeToRun>false</WakeToRun>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>7</Priority>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{command}</Command>
                  <Arguments>{Argument}</Arguments>
                  <WorkingDirectory>{folder}</WorkingDirectory>
                </Exec>
              </Actions>
            </Task>
            """;
    }

    private static int Run(params string[] arguments)
    {
        try
        {
            var start = new ProcessStartInfo("schtasks.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            process.StandardOutput.ReadToEnd();
            process.StandardError.ReadToEnd();
            process.WaitForExit(15_000);
            return process.HasExited ? process.ExitCode : -1;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return -1;
        }
    }

    // MARK: The next backup, for a launch that has nothing to do

    /// <summary>Where the app writes when the next automatic backup is due, so a scheduled launch before then quits at once.</summary>
    public static string NextBackupFile(string dataDirectory) => Path.Combine(dataDirectory, "NextBackup.txt");

    public static void WriteNextBackup(string dataDirectory, DateTime? next)
    {
        var file = NextBackupFile(dataDirectory);
        try
        {
            if (next is { } date) File.WriteAllText(file, date.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture));
            else File.Delete(file);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Whether a scheduled launch has nothing to do: the next backup is later (as the app last said).</summary>
    public static bool IsNotDueYet(string dataDirectory)
    {
        try
        {
            var text = File.ReadAllText(NextBackupFile(dataDirectory)).Trim();
            return DateTime.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var next)
                   && next.ToUniversalTime() > DateTime.UtcNow;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
