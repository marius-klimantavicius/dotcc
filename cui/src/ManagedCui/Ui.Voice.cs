using static global::Managed.Forms.Cui;

namespace Cui.Managed;

public enum VoiceOwner : byte { You, Reply }

[Flags]
public enum VoiceSessionActions { None = 0, Mute = 1, End = 2 }

public record struct VoicePlayback(float Duration, float Position = 0, float Speed = 1, bool Playing = false);

public sealed unsafe partial class Ui
{
    public const float SilentVoiceLevel = -1;

    public static void ResampleVoice(ReadOnlySpan<float> levels, Span<float> output)
    {
        if (levels.Overlaps(output)) throw new ArgumentException("Voice resampling needs separate input and output storage.", nameof(output));
        fixed (float* input = levels)
        fixed (float* samples = output)
            cui_voice_resample(input, levels.Length, samples, output.Length);
    }

    public int VoiceNote(string id, ReadOnlySpan<float> levels, ref VoicePlayback playback, bool mine = false)
    {
        CheckFrame();
        var note = new cui_voice_note
        {
            levels = CopyFrameValues(levels), count = levels.Length, position = playback.Position,
            duration = playback.Duration, speed = playback.Speed, playing = playback.Playing
        };
        var opts = new cui_voice_note_opts { mine = mine };
        using var utf8 = new ScopedUtf8(id, stackalloc byte[256]);
        int actions;
        fixed (byte* name = utf8.Bytes)
            actions = cui_voice_note_ex(_ctx, name, &note, &opts);
        playback = new VoicePlayback(note.duration, note.position, note.speed, note.playing != 0);
        return actions;
    }

    public VoiceSessionActions VoiceSession(string id, VoiceState state, ReadOnlySpan<float> levels, ReadOnlySpan<byte> owners,
        string transcript, string upcoming, VoiceOwner speaker, ref bool muted)
    {
        CheckFrame();
        CheckOptional(levels.Length, owners.Length, nameof(owners));
        CBool nativeMuted = muted;
        using var utf8 = new ScopedUtf8(id, stackalloc byte[256]);
        using var transcriptUtf8 = new ScopedUtf8(transcript, stackalloc byte[256]);
        using var upcomingUtf8 = new ScopedUtf8(upcoming, stackalloc byte[256]);
        int actions;
        fixed (byte* name = utf8.Bytes, spoken = transcriptUtf8.Bytes, next = upcomingUtf8.Bytes)
        {
            var opts = new cui_voice_session_opts
            {
                owners = CopyFrameValues(owners), transcript = spoken, upcoming = next,
                speaker = (cui_voice_owner)CheckEnum(speaker), muted = &nativeMuted
            };
            actions = cui_voice_session_ex(_ctx, name, (cui_voice_state)CheckEnum(state),
                CopyFrameValues(levels), levels.Length, &opts);
        }
        muted = nativeMuted != 0;
        return (VoiceSessionActions)actions;
    }

    public void VoiceWave(string id, ReadOnlySpan<float> levels, ReadOnlySpan<byte> owners)
    {
        CheckFrame();
        CheckOptional(levels.Length, owners.Length, nameof(owners));
        var opts = new cui_voice_wave_opts { owners = CopyFrameValues(owners) };
        using var utf8 = new ScopedUtf8(id, stackalloc byte[256]);
        fixed (byte* name = utf8.Bytes)
            cui_voice_wave_ex(_ctx, name, CopyFrameValues(levels), levels.Length, &opts);
    }

    public bool VoiceWave(string id, ReadOnlySpan<float> levels, ref float progress)
    {
        CheckFrame();
        using var utf8 = new ScopedUtf8(id, stackalloc byte[256]);
        fixed (byte* name = utf8.Bytes)
        fixed (float* pointer = &progress)
        {
            var opts = new cui_voice_wave_opts { progress = pointer };
            return cui_voice_wave_ex(_ctx, name, CopyFrameValues(levels), levels.Length, &opts) != 0;
        }
    }
}
