using Cui.Managed;

namespace Cui.ManagedGallery;

public sealed partial class GalleryDemo
{
    private const int voiceRate = 20;
    private const double voiceInterval = 1.0 / voiceRate;

    private sealed class VoiceMessage(float[] levels, float duration, bool mine)
    {
        public readonly float[] Levels = levels;
        public readonly bool Mine = mine;
        public VoicePlayback Playback = new(duration);
    }

    private readonly record struct VoiceTurn(VoiceOwner Speaker, float Seconds, bool Thinking, string? Text);

    private static readonly VoiceTurn[] voiceScript =
    [
        new(VoiceOwner.You, 3.2f, false, "What's the weather like tomorrow morning?"),
        new(VoiceOwner.Reply, 1.4f, true, null),
        new(VoiceOwner.Reply, 4.2f, false, "Clear and cool, about 9 degrees at eight, warming to 15 by noon."),
        new(VoiceOwner.You, 2.4f, false, "Should I bring a jacket?"),
        new(VoiceOwner.Reply, 1.1f, true, null),
        new(VoiceOwner.Reply, 3, false, "A light one, yes. It's breezy until around ten.")
    ];

    private static readonly float voiceScriptDuration = voiceScript.Sum(turn => turn.Seconds);
    private readonly List<VoiceMessage> voiceMessages = new(8);
    private readonly float[] voiceTake = new float[600], voiceCall = new float[240], voiceClip = new float[160];
    private readonly byte[] voiceCallOwners = new byte[240];
    private TextBuffer? voiceDraft;
    private int takeCount, callCount;
    private double previousVoiceTime = -1, callStart, nextVoiceLevel;
    private bool voiceRecording, voiceMuted;
    private float clipProgress = .3f;

    private static float VoiceNoise(float t, float s) =>
        (MathF.Sin(t * 1.7f + s) * .5f + MathF.Sin(t * 3.1f + s * 2.3f) * .3f + MathF.Sin(t * 7.3f + s * .7f) * .2f) * .5f + .5f;

    private static float VoiceLevel(float t, float s) =>
        (MathF.Sin(t * 2.6f + s) > -.45f ? 1 : .06f) * (.28f + VoiceNoise(t * 2.4f, s) * .72f);

    private static int VoiceTurnAt(float time, out float into)
    {
        time %= voiceScriptDuration;
        for (var i = 0; i < voiceScript.Length; i++)
        {
            if (time < voiceScript[i].Seconds)
            {
                into = time;
                return i;
            }
            time -= voiceScript[i].Seconds;
        }

        into = 0;
        return 0;
    }

    private void AdvanceVoiceCall(double now)
    {
        while (nextVoiceLevel <= now)
        {
            float t = (float)nextVoiceLevel;
            if (voiceRecording && takeCount < voiceTake.Length)
                voiceTake[takeCount++] = .85f * VoiceLevel(t * 1.1f, 1.7f);

            var turn = voiceScript[VoiceTurnAt(t - (float)callStart, out _)];
            if (callCount == voiceCall.Length)
            {
                voiceCall.AsSpan(1).CopyTo(voiceCall);
                voiceCallOwners.AsSpan(1).CopyTo(voiceCallOwners);
                callCount--;
            }
            var level = turn.Thinking ? Ui.SilentVoiceLevel :
                turn.Speaker == VoiceOwner.You ? voiceMuted ? 0 : .8f * VoiceLevel(t * 1.3f, 2) : VoiceLevel(t * 1.4f, 5);
            voiceCallOwners[callCount] = (byte)turn.Speaker;
            voiceCall[callCount++] = level;
            nextVoiceLevel += voiceInterval;
        }
        if (nextVoiceLevel - now > 1) nextVoiceLevel = now;
    }

    private void DrawVoice(Ui ui)
    {
        var now = ui.Time();
        var elapsed = previousVoiceTime < 0 ? 0 : (float)(now - previousVoiceTime);
        previousVoiceTime = now;
        if (voiceMessages.Count == 0)
        {
            var levels = new float[64];
            for (var i = 0; i < levels.Length; i++)
                levels[i] = (.2f + VoiceNoise(i * .3f, .4f) * .8f) * (MathF.Sin(i * .45f + .4f) > -.7f ? 1 : .15f);
            voiceMessages.Add(new VoiceMessage(levels, 9, false));
        }

        AdvanceVoiceCall(now);
        Section(ui, "Voice messages", "Press the microphone to record: the strip scrolls with the level. Cancel throws the take away, send adds it below.");
        using (ui.ColumnBegin(new Box { Gap = 10, Width = Size.Fill, MaxWidth = 620 }))
        {
            for (var i = 0; i < voiceMessages.Count; i++)
            {
                var message = voiceMessages[i];
                ref var playback = ref message.Playback;
                if (playback.Playing)
                {
                    playback.Position += elapsed * (playback.Speed > 0 ? playback.Speed : 1);
                    if (playback.Position >= playback.Duration) (playback.Position, playback.Playing) = (0, false);
                    ui.RequestWakeup(1f / 30);
                }
                using var scope = ui.PushIdInt(i);
                ui.VoiceNote("note", message.Levels, ref playback, message.Mine);
            }

            voiceDraft ??= Own(new TextBuffer(256));
            var actions = (ComposerActions)ui.ChatComposer("composer", voiceDraft, new ComposerOpts
            {
                Placeholder = "Message", Mic = true, Recording = voiceRecording,
                Levels = voiceTake.AsMemory(0, takeCount), RecordSeconds = (float)takeCount / voiceRate
            });
            if ((actions & ComposerActions.Record) != 0) (voiceRecording, takeCount) = (true, 0);
            if ((actions & ComposerActions.Cancel) != 0) voiceRecording = false;
            if ((actions & ComposerActions.Voice) != 0)
            {
                voiceRecording = false;
                if (voiceMessages.Count == 8) voiceMessages.RemoveAt(1);
                var levels = new float[64];
                Ui.ResampleVoice(voiceTake.AsSpan(0, takeCount), levels);
                voiceMessages.Add(new VoiceMessage(levels, (float)takeCount / voiceRate, true));
            }
            if ((actions & ComposerActions.Send) != 0) voiceDraft.Set("");
            if (voiceRecording) ui.RequestWakeup((float)voiceInterval);
        }

        Section(ui, "Voice session", "Both voices on one timeline, with the live transcript. While it thinks there is no sound, so the strip stays flat.");
        var index = VoiceTurnAt((float)(now - callStart), out var into);
        var current = voiceScript[index];
        var spoken = current.Thinking ? voiceScript[index - 1] : current;
        var state = current.Thinking ? VoiceState.Thinking :
            current.Speaker == VoiceOwner.Reply ? VoiceState.Speaking : voiceMuted ? VoiceState.Muted : VoiceState.Listening;
        var reveal = current.Thinking ? 1 : into / current.Seconds * 1.15f;
        var words = spoken.Text!;
        var shown = reveal >= 1 ? words.Length : (int)(words.Length * reveal);
        using (ui.CardBegin(new CardOpts { Pad = 20, Width = Size.Fill, MaxWidth = 620 }))
        {
            var actions = ui.VoiceSession("call", state, voiceCall.AsSpan(0, callCount), voiceCallOwners.AsSpan(0, callCount),
                words[..shown], words[shown..], spoken.Speaker, ref voiceMuted);
            if ((actions & VoiceSessionActions.End) != 0)
            {
                (callStart, callCount) = (now, 0);
                ui.Toast("Call ended", new ToastOpts { Description = "A new one starts from the top." });
            }
        }

        ui.RequestWakeup((float)voiceInterval);
        Section(ui, "Voice waveform", "The strip on its own: the newest levels scroll in from the right, a finished clip fits the width and seeks.");
        for (var i = 0; i < voiceClip.Length; i++)
            voiceClip[i] = (.2f + VoiceNoise(i * .22f, 1.3f) * .8f) * (MathF.Sin(i * .12f + 1) > -.75f ? 1 : .1f);

        using var wave = ui.ColumnBegin(new Box { Gap = 12, Width = Size.Fill, MaxWidth = 620 });
        ui.VoiceWave("live", voiceCall.AsSpan(0, callCount), voiceCallOwners.AsSpan(0, callCount));
        ui.VoiceWave("clip", voiceClip, ref clipProgress);
    }
}
