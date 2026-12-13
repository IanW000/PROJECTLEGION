using UnityEngine;

namespace ProjectLegion.Showcase
{
    // One voice per cue. Dense volleys share the leading transient.
    internal sealed class PulseAudio
    {
        private readonly AudioSource[] _voices = new AudioSource[4];
        private readonly double[] _next = new double[4];

        internal PulseAudio(GameObject owner)
        {
            for (int i = 0; i < _voices.Length; i++)
            {
                var voice = _voices[i] = owner.AddComponent<AudioSource>();
                voice.playOnAwake = false;
                voice.spatialBlend = 0;
                voice.clip = Synthesize(i);
            }
        }

        internal void Trigger(int cue, double now, float gain)
        {
            if (gain <= 0 || now < _next[cue]) return;
            var voice = _voices[cue];
            _next[cue] = now + (cue == 3 ? .28 : .12);
            voice.volume = gain;
            voice.Play();
        }

        private static AudioClip Synthesize(int cue)
        {
            const int rate = 24000;
            bool burst = cue == 3, hit = cue == 2;
            var samples = new float[burst ? 9600 : hit ? 1104 : 2352];
            var noise = new System.Random(711 + cue);
            float phase = 0, filtered = 0;
            float pitch = burst ? 175 : hit ? 510 : cue == 0 ? 1160 : 790;
            for (int i = 0; i < samples.Length; i++)
            {
                float t = (float)i / samples.Length;
                phase += 2 * Mathf.PI * pitch * Mathf.Exp(-1.65f*t) / rate;
                filtered = Mathf.Lerp(filtered, (float)noise.NextDouble()*2-1, burst ? .17f : .65f);
                float envelope = Mathf.Min(1, i/48f) * (1-t)*(1-t);
                samples[i] = envelope * (Mathf.Sin(phase)*(hit ? .15f : .53f) +
                    filtered*(burst || hit ? .75f : .06f));
            }
            var clip = AudioClip.Create("Beacon cue "+cue,samples.Length,1,rate,false);
            clip.SetData(samples,0);
            return clip;
        }

        internal void Release()
        {
            foreach (var voice in _voices)
            {
                if (!voice) continue;
                voice.Stop();
                Object.Destroy(voice.clip);
                Object.Destroy(voice);
            }
        }
    }
}
