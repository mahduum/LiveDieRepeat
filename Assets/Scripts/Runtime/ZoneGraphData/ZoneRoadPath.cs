using Unity.Collections;
using Unity.Mathematics;

namespace Runtime.ZoneGraphData
{
    /* The centre line of a road as chords, to find places on it by their distance from its start. Measured like ZoneGraphRoads.ShortenEnd does. */
    public sealed class ZoneRoadPath
    {
        private const int Steps = 32;

        public readonly float3[] Positions;
        /* Distance from the start at each position. */
        public readonly float[] Distances;
        public readonly MinMaxAABB Bounds = MinMaxAABB.Empty;

        public float Length => Distances[Distances.Length - 1];

        public ZoneRoadPath(NativeArray<ZoneRoadPoint> points, bool isClosed)
        {
            int curves = isClosed ? points.Length : points.Length - 1;
            Positions = new float3[curves * Steps + 1];
            Distances = new float[Positions.Length];
            Positions[0] = points[0].Position;
            Bounds.Encapsulate(Positions[0]);
            for (int i = 1; i < Positions.Length; i++)
            {
                int curve = (i - 1) / Steps;
                Positions[i] = ZoneGraphRoads.EvaluateCurve(points[curve], points[(curve + 1) % points.Length], (float)(i - curve * Steps) / Steps);
                Distances[i] = Distances[i - 1] + math.distance(Positions[i - 1], Positions[i]);
                Bounds.Encapsulate(Positions[i]);
            }
        }

        /* The curve and the time on it, for ZoneGraphRoads.Split. */
        public void FindCurve(float distance, out int curve, out float t)
        {
            int chord = FindChord(distance, out float part);
            curve = chord / Steps;
            t = (chord - curve * Steps + part) / Steps;
        }

        public float3 GetPosition(float distance)
        {
            int chord = FindChord(distance, out float part);
            return math.lerp(Positions[chord], Positions[chord + 1], part);
        }

        /* Direction of travel. */
        public float3 GetDirection(float distance)
        {
            int chord = FindChord(distance, out _);
            return ZoneShapeUtilities.SafeDirection(Positions[chord + 1] - Positions[chord], float3.zero);
        }

        private int FindChord(float distance, out float part)
        {
            int low = 0, high = Distances.Length - 1;
            while (high - low > 1)
            {
                int middle = (low + high) / 2;
                if (Distances[middle] <= distance) low = middle; else high = middle;
            }
            float length = Distances[high] - Distances[low];
            part = length > 0f ? math.saturate((distance - Distances[low]) / length) : 0f;
            return low;
        }
    }
}
