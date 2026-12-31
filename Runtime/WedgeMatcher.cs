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
            triangle[MeshDataHelpers.GetTriangleCornerIndex(geometry, vertex)];

        /// <summary>Finds one-to-one wedge replacements when one shared vertex absorbs another.</summary>
        /// <param name="survivingGeometryVertex">The shared vertex that survives the collapse.</param>
        /// <param name="absorbedGeometryVertex">The shared vertex absorbed by the surviving vertex.</param>
        /// <returns>Zero to two pairs, each ordered as (replaced wedge, replacement wedge).</returns>
        /// <remarks>
        /// At most two triangles may contain the shared edge. Only those triangles can supply
        /// pairs. Identical pairs are returned once. Pairs that share only one endpoint
        /// are both omitted.
        /// </remarks>
        public WedgeMatches FindWedgeReplacements(int survivingGeometryVertex, int absorbedGeometryVertex)
        {
            FixedList32Bytes<int2> pairs = default;
            if (!GeometryFaces.TryGetFirstValue(absorbedGeometryVertex, out int triangle, out var iterator))
                return default;
            do
            {
                var wedges = Triangles[triangle];
                var geometry = GetGeometryTriangle(wedges, GeometryParents);
                if (math.all(geometry != survivingGeometryVertex))
                {
                    continue;
                }
                var pair = new int2(WedgeAt(wedges, geometry, absorbedGeometryVertex),
                    WedgeAt(wedges, geometry, survivingGeometryVertex));
                if (pairs.Length == 0)
                {
                    pairs.Add(pair);
                    continue;
                }

                var different = pairs[0] != pair;
                if (math.all(different))
                {
                    pairs.Add(pair);
                }
                else if (math.any(different))
                {
                    pairs.Clear();
                }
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

        /// <summary>Gets a pair with the replaced wedge in <c>x</c> and its replacement in <c>y</c>.</summary>
        public int2 this[int index] => pairs[index];

        /// <summary>Checks whether a wedge is the replacement in any accepted pair.</summary>
        public bool IsReplacementWedge(int wedge)
        {
            for (int i = 0; i < Count; i++)
            {
                if (this[i].y == wedge) return true;
            }

            return false;
        }

        /// <summary>Looks up the replacement for a wedge being replaced.</summary>
        /// <param name="replacedWedge">The wedge index to replace.</param>
        /// <param name="replacementWedge">The replacement wedge index, or -1 if no pair was accepted.</param>
        /// <returns>Whether the wedge has a replacement.</returns>
        public bool TryGetReplacement(int replacedWedge, out int replacementWedge)
        {
            for (int i = 0; i < Count; i++)
            {
                var pair = this[i];
                if (pair.x != replacedWedge) continue;
                replacementWedge = pair.y;
                return true;
            }

            replacementWedge = -1;
            return false;
        }
    }
}
