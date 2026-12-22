// Read-only: the loudest level Windows' audio meter shows for one process over a few seconds, on every output device.
using NAudio.CoreAudioApi;
int pid = int.Parse(args[0]); double secs = args.Length > 1 ? double.Parse(args[1]) : 3;
var devices = new MMDeviceEnumerator().EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active).ToList();
float peak = 0; int sessions = 0; string state = "none";
var until = DateTime.UtcNow.AddSeconds(secs);
while (DateTime.UtcNow < until)
{
    sessions = 0;
    foreach (var d in devices)
    {
        var m = d.AudioSessionManager; m.RefreshSessions();
        for (int i = 0; i < m.Sessions.Count; i++)
        {
            var s = m.Sessions[i];
            if (s.GetProcessID != pid) continue;
            sessions++; state = s.State.ToString();
            peak = Math.Max(peak, s.AudioMeterInformation.MasterPeakValue);
        }
    }
    Thread.Sleep(40);
}
Console.WriteLine($"sessions={sessions} state={state} peak={peak:0.0000}");
// what each session is, to tell a playback stream from a capture of what the speakers play
foreach (var d in devices)
{
    var m = d.AudioSessionManager; m.RefreshSessions();
    for (int i = 0; i < m.Sessions.Count; i++)
    {
        var s = m.Sessions[i];
        if (s.GetProcessID != pid) continue;
        Console.WriteLine($"  on '{d.FriendlyName}': {s.State}, id {s.GetSessionInstanceIdentifier}");
    }
}
