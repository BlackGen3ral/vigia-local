using System.Diagnostics;
using System.IO;
using System.Media;
using System.Speech.Synthesis;
using System.Windows.Media;
using System.Windows.Threading;

namespace Vigia;

internal sealed class ArrivalAudio : IDisposable
{
    private MediaPlayer? player;
    private SpeechSynthesizer? speech;
    private SoundPlayer? chime;
    private SoundPlayer? alarm;
    private readonly DispatcherTimer afterAlarm = new() { Interval = TimeSpan.FromSeconds(1.7) };
    private string pending = "";
    private bool speechChecked;

    public ArrivalAudio() => afterAlarm.Tick += (_, _) => { afterAlarm.Stop(); Announce(pending, null); };

    public void Play(int people) => Announce(people == 1 ? "Uma pessoa chegou." : $"{people} pessoas chegaram.", $"{people}.mp3");
    public void Say(string text) => Announce(text, null);

    // A louder, different sound first, so danger is never taken for a customer.
    public void Warn(string text)
    {
        try
        {
            player?.Close();
            speech?.SpeakAsyncCancelAll();
            alarm ??= Load("Vigia.Danger.wav");
            alarm.Play();
            pending = text;
            afterAlarm.Stop();
            afterAlarm.Start();
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException)
        {
            Debug.WriteLine(ex.Message);
            Announce(text, null);
        }
    }

    private static SoundPlayer Load(string name) => new(typeof(ArrivalAudio).Assembly.GetManifestResourceStream(name)
        ?? throw new InvalidOperationException("Som do Vigia indisponível."));

    private void Announce(string text, string? recording)
    {
        try
        {
            afterAlarm.Stop();
            player?.Close();
            speech?.SpeakAsyncCancelAll();
            string personalVoice = Path.Combine(AppContext.BaseDirectory, "voice-casa");
            string voiceFolder = Directory.Exists(personalVoice)
                ? personalVoice : Path.Combine(AppContext.BaseDirectory, "voice");
            string? clip = recording is null ? null : Path.Combine(voiceFolder, recording);
            if (File.Exists(clip))
            {
                if (player is null)
                {
                    player = new MediaPlayer();
                    player.MediaFailed += (_, _) => PlayChime();
                }
                player.Open(new Uri(clip));
                player.Play();
                return;
            }

            if (!speechChecked)
            {
                speechChecked = true;
                using var candidate = new SpeechSynthesizer();
                var voice = candidate.GetInstalledVoices().Where(voice => voice.Enabled)
                    .Select(voice => voice.VoiceInfo)
                    .Where(voice => voice.Culture.TwoLetterISOLanguageName == "pt")
                    .OrderByDescending(voice => voice.Culture.Name == "pt-BR").FirstOrDefault();
                if (voice is not null)
                {
                    speech = new SpeechSynthesizer();
                    speech.SelectVoice(voice.Name);
                }
            }
            if (speech is not null)
            {
                speech.SpeakAsync(text);
                return;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or PlatformNotSupportedException or System.Runtime.InteropServices.COMException)
        {
            Debug.WriteLine(ex.Message);
        }
        PlayChime();
    }

    private void PlayChime()
    {
        try
        {
            chime ??= Load("Vigia.Arrival.wav");
            chime.Play();
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException)
        {
            Debug.WriteLine(ex.Message);
        }
    }

    public void Dispose()
    {
        afterAlarm.Stop();
        alarm?.Stop();
        alarm?.Stream?.Dispose();
        alarm?.Dispose();
        player?.Close();
        speech?.Dispose();
        chime?.Stop();
        chime?.Stream?.Dispose();
        chime?.Dispose();
    }
}
