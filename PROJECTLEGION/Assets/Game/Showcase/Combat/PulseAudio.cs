using UnityEngine;

namespace ProjectLegion.Showcase
{
    // One voice per cue. Dense volleys share the leading transient.
    internal sealed class PulseAudio
    {
        private readonly AudioSource[] _voices = new AudioSource[6];
        private readonly double[] _next = new double[6];

        private readonly AudioSource _promotion;
        private readonly AudioClip[] _chimes = new AudioClip[3];
        private double _nextChime;

        internal PulseAudio(GameObject owner)
        {
            for (int i = 0; i < _voices.Length; i++)
            {
                var voice = _voices[i] = owner.AddComponent<AudioSource>();
                voice.playOnAwake = false;
                voice.spatialBlend = 0;
                voice.clip = Synthesize(i);
            }
            _promotion = owner.AddComponent<AudioSource>();
            _promotion.playOnAwake = false;
            _promotion.spatialBlend = 0;
            _chimes[0] = Chime("Veteran", .095f, .18f, 523.25f, 659.25f);
            _chimes[1] = Chime("Elite", .085f, .24f, 659.25f, 830.61f, 987.77f);
            _chimes[2] = Chime("Ace", .076f, .32f, 783.99f, 987.77f, 1174.66f, 1567.98f);
        }

        internal void Trigger(int cue, double now, float gain)
        {
            if (gain <= 0 || now < _next[cue]) return;
            var voice = _voices[cue];
            _next[cue] = now + (cue == 3 ? .28 : .12);
            voice.volume = gain;
            voice.Play();
        }

        private bool _charging;
        internal void Charge(bool active,float volume)
        {
            if (_charging==active) return;
            _charging=active;
            if(active) Trigger(4,Time.unscaledTimeAsDouble,volume);
            else _voices[4].Stop();
        }

        internal void Promote(int rank, double now, float volume)
        {
            if (volume <= 0 || now < _nextChime) return;
            var clip = _chimes[rank-1];
            _nextChime = now + clip.length;
            _promotion.clip = clip;
            _promotion.volume = volume;
            _promotion.Play();
        }

        private static AudioClip Chime(string name, float spacing, float tail, params float[] notes)
        {
            const int rate = 24000;
            int last = notes.Length-1;
            var samples = new float[Mathf.CeilToInt((spacing*last+tail)*rate)];
            for (int n=0; n<=last; n++)
            {
                int start = Mathf.RoundToInt(n*spacing*rate);
                float duration = n==last ? tail : spacing*1.45f;
                float gain = n==last ? .68f : .48f;
                for (int i=start; i<samples.Length; i++)
                {
                    float t = (float)(i-start)/rate;
                    if (t>=duration) break;
                    float phase = 2*Mathf.PI*notes[n]*t;
                    float decay = 1-t/duration;
                    float env = Mathf.Min(1,t/.005f)*decay*decay;
                    float tone = Mathf.Sin(phase) + .09f*last*Mathf.Sin(phase*2);
                    if (last==3 && n==last) tone += .24f*Mathf.Sin(phase*1.5f);
                    samples[i] += gain*env*tone;
                }
            }
            var clip = AudioClip.Create("Promotion "+name,samples.Length,1,rate,false);
            clip.SetData(samples,0);
            return clip;
        }

        private static AudioClip Synthesize(int cue)
        {
            const int rate = 24000;
            bool burst = cue == 3 || cue==5, hit = cue == 2;
            var samples = new float[cue==4 ? rate : burst ? 9600 : hit ? 1104 : 2352];
            var noise = new System.Random(711 + cue);
            float phase = 0, filtered = 0;
            float pitch = burst ? 175 : hit ? 510 : cue == 0 ? 1160 : 790;
            for (int i = 0; i < samples.Length; i++)
            {
                float t = (float)i / samples.Length;
                if(cue==4)
                {
                    phase+=2*Mathf.PI*(125+510*t*t)/rate;
                    samples[i]=.28f*Mathf.Sin(phase)*Mathf.Sin(t*Mathf.PI);
                    continue;
                }
                if(cue==5) pitch=105;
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
            if (_promotion)
            {
                _promotion.Stop();
                Object.Destroy(_promotion);
            }
            foreach (var clip in _chimes) Object.Destroy(clip);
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
