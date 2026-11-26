using System;
using System.IO;
using System.Media;

namespace Yappity
{
    // Synthesizes quiet, gentle two-tone start/stop chimes in memory so there are no
    // extra sound files to ship and nothing touches Windows' harsh system beeps.
    internal static class Sounds
    {
        static readonly byte[] StartWav = Chime(523.25, 659.25, 115, 0.09);
        static readonly byte[] StopWav = Chime(587.33, 440.00, 115, 0.08);
        static SoundPlayer active;

        public static void PlayStart() { Play(StartWav); }
        public static void PlayStop() { Play(StopWav); }

        static void Play(byte[] wav)
        {
            try
            {
                if (active != null) { active.Dispose(); active = null; }
                active = new SoundPlayer(new MemoryStream(wav, false));
                active.Play();
            }
            catch (Exception) { }
        }

        static byte[] Chime(double hz1, double hz2, int totalMs, double amp)
        {
            const int rate = 22050;
            int total = rate * totalMs / 1000;
            int half = total / 2;
            byte[] pcm = new byte[total * 2];
            for (int i = 0; i < total; i++)
            {
                double t = i / (double)rate;
                double freq = i < half ? hz1 : hz2;
                double localPos = i < half ? (i / (double)half) : ((i - half) / (double)(total - half));
                // Smooth sine envelope per note so there are no clicks.
                double env = Math.Sin(Math.PI * localPos);
                short sample = (short)(Math.Sin(2 * Math.PI * freq * t) * env * amp * 32767.0);
                pcm[i * 2] = (byte)(sample & 0xFF);
                pcm[i * 2 + 1] = (byte)((sample >> 8) & 0xFF);
            }
            using (var ms = new MemoryStream(pcm.Length + 44))
            using (var w = new BinaryWriter(ms))
            {
                w.Write(new[] { (byte)'R', (byte)'I', (byte)'F', (byte)'F' });
                w.Write(36 + pcm.Length);
                w.Write(new[] { (byte)'W', (byte)'A', (byte)'V', (byte)'E' });
                w.Write(new[] { (byte)'f', (byte)'m', (byte)'t', (byte)' ' });
                w.Write(16);
                w.Write((short)1);
                w.Write((short)1);
                w.Write(rate);
                w.Write(rate * 2);
                w.Write((short)2);
                w.Write((short)16);
                w.Write(new[] { (byte)'d', (byte)'a', (byte)'t', (byte)'a' });
                w.Write(pcm.Length);
                w.Write(pcm);
                w.Flush();
                return ms.ToArray();
            }
        }
    }
}
