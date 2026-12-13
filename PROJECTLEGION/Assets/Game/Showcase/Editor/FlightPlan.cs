using UnityEngine;

namespace ProjectLegion.Showcase.Editor
{
    // Camera key = pitch, yaw, boom distance. Anchors are world positions.
    internal readonly struct FlightPlan
    {
        internal readonly string Name;
        internal readonly int Frames;
        internal readonly Vector3 Start, Goal, LookIn, LookOut, In, Out;
        internal FlightPlan(string name, float seconds, Vector3 start, Vector3 goal,
            Vector3 from, Vector3 to, Vector3 first, Vector3 last)
        {
            Name = name;
            Frames = Mathf.RoundToInt(seconds * 30);
            Start = start;
            Goal = goal;
            LookIn = from;
            LookOut = to;
            In = first;
            Out = last;
        }

        internal void Pose(Camera camera, float fraction)
        {
            float t = Mathf.SmoothStep(0,1,fraction);
            var lens = Vector3.Lerp(In,Out,t);
            var rotation = Quaternion.Euler(lens.x,lens.y,0);
            var focus = Vector3.Lerp(LookIn,LookOut,t);
            camera.transform.SetPositionAndRotation(focus - rotation * Vector3.forward * lens.z, rotation);
        }

        internal static readonly FlightPlan[] Reel =
        {
            new("01_Plaza", 6.5f, new(2,0,-17), new(2,0,6),
                new(2,0,-15),new(2,0,6), new(40,-32,19),new(52,18,24)),
            new("02_Transfer", 13.5f, new(2,0,-3),new(2.5f,0,17),
                new(2,0,2),new(2,0,13), new(59,-22,29),new(66,15,28)),
            new("03_Crossing", 7, new(2,0,-12),new(2,0,10),
                new(2,0,-2),new(3,0,1), new(55,66,25),new(48,108,26)),
            new("04_Recovery", 14.5f, new(2,0,-15),new(2,0,5),
                new(2,0,-11),new(2,0,-1), new(60,10,22),new(63,-18,27)),
            new("05_Ascent", 11.5f, new(2,0,-3),new(3,6,38),
                new(2,0,1),new(3,6,36), new(14,84,22),new(33,62,26)),
            new("06_Basin", 4, new(3,6,37),new(3,6,37),
                new(3,6,36),new(0,2,16), new(36,-28,22),new(43,-12,59))
        };
    }
}
