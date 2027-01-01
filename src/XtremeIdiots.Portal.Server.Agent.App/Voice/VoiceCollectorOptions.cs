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
        if (PollIntervalSeconds is < 30 or > 60 || CommandIntervalMilliseconds is < 500 or > 3000)
        {
            throw new InvalidOperationException("Voice collector polling must be 30-60 seconds and command pacing 500-3000 milliseconds to respect Repository's 120-second freshness window.");
        }
    }
}
