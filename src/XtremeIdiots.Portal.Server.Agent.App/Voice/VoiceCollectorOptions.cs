namespace XtremeIdiots.Portal.Server.Agent.App.Voice;

public sealed class VoiceCollectorOptions
{
    public const string SectionName = "VoiceCollector";
    public bool Enabled { get; set; }
    public bool ConnectionIdentityVerified { get; set; }
    public int PollIntervalSeconds { get; set; } = 60;
    public int CommandIntervalMilliseconds { get; set; } = 1000;

    public void Validate()
    {
        if (PollIntervalSeconds is < 30 or > 3600 || CommandIntervalMilliseconds is < 500 or > 10000)
        {
            throw new InvalidOperationException("Voice collector polling must be 30-3600 seconds and command pacing 500-10000 milliseconds.");
        }
    }
}
