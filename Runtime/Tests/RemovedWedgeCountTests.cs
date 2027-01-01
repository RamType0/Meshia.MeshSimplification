using NUnit.Framework;
using Unity.Collections;
using Unity.Mathematics;

namespace Meshia.MeshSimplification.Tests
{
    public class RemovedWedgeCountTests
    {
        [TestCase("NoSharedFace", 0, new int[] { 0, 1, 2, 3 }, new int[] { 1, 2, 3 })]
        [TestCase("SingleFace", 3, new int[] { 0, 1, 2 }, new int[] { 0, 1, 2 })]
        [TestCase("IdenticalPairs", 4, new int[] { 0, 1, 2, 3 }, new int[] { 0, 1, 2, 1, 0, 3 })]
        [TestCase("DistinctPairs", 6, new int[] { 0, 1, 2, 0, 1, 3 }, new int[] { 0, 1, 2, 4, 3, 5 })]
        [TestCase("ConflictingPairs", 2, new int[] { 0, 1, 2, 0, 3, 4 }, new int[] { 0, 1, 2, 1, 3, 4, 1, 2, 4 })]
        [TestCase("IncomingReference", 2, new int[] { 0, 1, 2, 3, 4 }, new int[] { 0, 1, 2, 1, 3, 4 })]
        [TestCase("ThirdWedgeStillReferenced", 2, new int[] { 0, 1, 2, 3, 4 }, new int[] { 0, 1, 2, 2, 3, 4 })]
        [TestCase("ThreeSharedFaces", 5, new int[] { 0, 1, 2, 3, 4 }, new int[] { 0, 1, 2, 1, 0, 3, 0, 1, 4 })]
        [TestCase("RepeatedGeometryCorner", 3, new int[] { 0, 1, 1 }, new int[] { 0, 1, 2 })]
        public void CountsWedgesThatLoseAllReferences(string scenario, int expected, int[] parentIds, int[] corners)
        {
            using var parents = new NativeList<int>(parentIds.Length, Allocator.Temp);
            using var triangles = new NativeArray<int3>(corners.Length / 3, Allocator.Temp);
            using var geometryFaces = new NativeParallelMultiHashMap<int, int>(corners.Length, Allocator.Temp);
            using var wedgeFaces = new NativeParallelMultiHashMap<int, int>(corners.Length, Allocator.Temp);
            foreach (int parentId in parentIds)
            {
                parents.Add(parentId);
            }

            var queue = new GeometryMergeQueue
            {
                Triangles = triangles,
                GeometryParents = parents,
                GeometryFaces = geometryFaces,
                VertexContainingTriangles = wedgeFaces
            };
            for (int face = 0; face < triangles.Length; face++)
            {
                int offset = 3 * face;
                var wedges = new int3(corners[offset], corners[offset + 1], corners[offset + 2]);
                queue.Triangles[face] = wedges;
                var geometry = WedgeMatcher.GetGeometryTriangle(wedges, parents.AsArray().AsReadOnlySpan());
                for (int corner = 0; corner < 3; corner++)
                {
                    if (corner == 0 || (wedges[corner] != wedges.x && (corner == 1 || wedges[corner] != wedges.y)))
                    {
                        wedgeFaces.Add(wedges[corner], face);
                    }

                    if (corner == 0 || (geometry[corner] != geometry.x && (corner == 1 || geometry[corner] != geometry.y)))
                    {
                        geometryFaces.Add(geometry[corner], face);
                    }
                }
            }
            Assert.That(queue.CountRemovedVertices(0, 1), Is.EqualTo(expected), scenario);
        }
    }
}
