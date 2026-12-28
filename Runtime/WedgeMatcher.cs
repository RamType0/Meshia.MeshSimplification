using System;
using Unity.Collections;
using Unity.Mathematics;

namespace Meshia.MeshSimplification
{
    readonly ref struct WedgeMatcher
    {
        readonly ReadOnlySpan<int3> Triangles;
        readonly ReadOnlySpan<int> GeometryParents;
        readonly NativeParallelMultiHashMap<int, int>.ReadOnly GeometryFaces;

        public WedgeMatcher(ReadOnlySpan<int3> triangles, ReadOnlySpan<int> geometryParents,
            NativeParallelMultiHashMap<int, int>.ReadOnly geometryFaces)
        {
            Triangles = triangles;
            GeometryParents = geometryParents;
            GeometryFaces = geometryFaces;
        }

        internal static int3 GetGeometryTriangle(int3 wedges, ReadOnlySpan<int> geometryParents) =>
            new int3(geometryParents[wedges.x], geometryParents[wedges.y], geometryParents[wedges.z]);

        static int WedgeAt(int3 triangle, int3 geometry, int vertex) =>
            triangle[geometry.x == vertex ? 0 : geometry.y == vertex ? 1 : 2];

        // The validated edge has at most two incident faces. Keep only distinct,
        // one-to-one matches (source, target), using -1 for an absent pair.
        public WedgeMatches FindMatches(int vertexA, int vertexB)
        {
            var first = new int2(-1);
            var second = new int2(-1);
            if (!GeometryFaces.TryGetFirstValue(vertexB, out int triangle, out var iterator))
                return new WedgeMatches(first, second);
            do
            {
                var wedges = Triangles[triangle];
                var geometry = GetGeometryTriangle(wedges, GeometryParents);
                if (!math.any(geometry == vertexA)) continue;
                var pair = new int2(WedgeAt(wedges, geometry, vertexB), WedgeAt(wedges, geometry, vertexA));
                if (first.x < 0)
                {
                    first = pair;
                    continue;
                }

                var same = first == pair;
                if (!math.any(same)) second = pair;
                else if (!math.all(same)) first = new int2(-1);
                break;
            } while (GeometryFaces.TryGetNextValue(out triangle, ref iterator));
            return new WedgeMatches(first, second);
        }
    }

    readonly struct WedgeMatches
    {
        public readonly int2 First;
        public readonly int2 Second;

        public WedgeMatches(int2 first, int2 second)
        {
            First = first;
            Second = second;
        }

        public bool TryGetTarget(int source, out int target)
        {
            target = source == First.x ? First.y : source == Second.x ? Second.y : -1;
            return target >= 0;
        }
    }
}
