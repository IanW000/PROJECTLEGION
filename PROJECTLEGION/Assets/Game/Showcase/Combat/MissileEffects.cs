using ProjectLegion.Gameplay;
using UnityEngine;

namespace ProjectLegion.Showcase
{
    public sealed partial class DroneEncounter
    {
        private void DrawFlight(MissileFlight flight)
        {
            Vector3 p = flight.Position;
            Vector3 axis = flight.Forward;
            var rank = flight.Shot.Rank;
            float power = 1+.17f*rank;
            var accent = flight.Shot.Hostile ? new Color(1,.09f,.025f) : new Color(.12f,.94f,1);
            var tail = p-axis*(.85f*power);
            Line(p,tail,.09f*power,accent);
            Line(p,p-axis*.55f,.047f,Color.white);
            Star(p,.17f*power,Color.white);
            if (rank>=2)
            {
                var side = Vector3.Cross(_forward,axis).normalized*.16f;
                Line(p,tail+side,.028f,accent);
                Line(p,tail-side,.028f,accent);
                if (rank==3)
                {
                    Line(p,tail-axis*.6f,.04f,new Color(1,.64f,.05f));
                    Star(tail,.15f,Color.white);
                }
            }
        }

        private void DrawBurst(PulseEvent hit,float age)
        {
            Vector3 center = hit.To;
            float fade = 1-age;
            var hot = new Color(1,.41f,.04f,fade);
            Star(center,fade*fade*(1+.23f*hit.Rank),hot);
            Star(center,.74f*fade*fade,Color.white);
            float size = hit.Radius*(1-fade*fade);
            for (int i=0;i<Circle.Length;i++)
            {
                var a = Circle[i];
                var b = Circle[(i+1)%Circle.Length];
                Line(center+a*size,center+b*size,.065f*fade,hot);
                if (hit.Rank==3)
                    Line(center+a*size*.74f,center+b*size*.74f,.044f*fade,new Color(1,.92f,.48f,fade));
                if (i%4==0)
                {
                    var spark = a+_up*(i%8==0 ? .7f : .25f);
                    Line(center+spark*size*.42f,center+spark*size*.64f,.038f*fade,hot);
                }
            }
        }
    }
}
