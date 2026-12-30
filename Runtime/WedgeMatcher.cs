using System;
using Unity.Collections;
using Unity.Mathematics;

namespace Meshia.MeshSimplification
{
    /// <summary>Finds attribute vertex replacements for a shared edge collapse.</summary>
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

        /// <summary>Finds one-to-one wedge replacements for a collapse from source to target.</summary>
        /// <param name="targetGeometryVertex">The shared vertex that survives the collapse.</param>
        /// <param name="sourceGeometryVertex">The shared vertex that is collapsed into the target.</param>
        /// <returns>Zero to two pairs, each ordered as (source wedge, target wedge).</returns>
        /// <remarks>
        /// The shared edge must have at most two incident faces. Only those faces can supply
        /// pairs. Identical pairs are returned once. Pairs that share only one endpoint
        /// are both omitted.
        /// </remarks>
        public WedgeMatches FindWedgeReplacements(int targetGeometryVertex, int sourceGeometryVertex)
        {
            FixedList32Bytes<int2> pairs = default;
            if (!GeometryFaces.TryGetFirstValue(sourceGeometryVertex, out int triangle, out var iterator))
                return default;
            do
            {
                var wedges = Triangles[triangle];
                var geometry = GetGeometryTriangle(wedges, GeometryParents);
                if (!math.any(geometry == targetGeometryVertex)) continue;
                var pair = new int2(WedgeAt(wedges, geometry, sourceGeometryVertex),
                    WedgeAt(wedges, geometry, targetGeometryVertex));
                if (pairs.Length == 0)
                {
                    pairs.Add(pair);
                    continue;
                }

                var same = pairs[0] == pair;
                if (!math.any(same)) pairs.Add(pair);
                else if (!math.all(same)) pairs.Clear();
                break;
            } while (GeometryFaces.TryGetNextValue(out triangle, ref iterator));
            return new WedgeMatches(pairs);
        }
    }

    /// <summary>Stores the accepted wedge replacements without allocating an array.</summary>
    readonly struct WedgeMatches
    {
        readonly FixedList32Bytes<int2> pairs;

        public WedgeMatches(FixedList32Bytes<int2> pairs)
        {
            this.pairs = pairs;
        }

        /// <summary>Gets the number of accepted replacement pairs.</summary>
        public int Count => pairs.Length;

        /// <summary>Gets a pair with the source in <c>x</c> and the target in <c>y</c>.</summary>
        public int2 this[int index] => pairs[index];

        /// <summary>Looks up the replacement for a source wedge.</summary>
        /// <param name="source">The wedge index to replace.</param>
        /// <param name="target">The replacement wedge index, or -1 if no pair was accepted.</param>
        /// <returns>Whether the source wedge has a replacement.</returns>
        public bool TryGetTarget(int source, out int target)
        {
            for (int i = 0; i < Count; i++)
            {
                var pair = this[i];
                if (pair.x != source) continue;
                target = pair.y;
                return true;
            }

            target = -1;
            return false;
        }
    }
}
