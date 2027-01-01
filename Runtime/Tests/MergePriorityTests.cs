using NUnit.Framework;
using Unity.Collections;
using Unity.Mathematics;

namespace Meshia.MeshSimplification.Tests
{
    public class MergePriorityTests
    {
        [TestCase(false, 2)]
        [TestCase(true, 0)]
        public void GeometryMergeCountsOnlyWedgesThatLoseAllFaces(bool conflictingMatch, int expected)
        {
            // The two edge faces use different wedges on each side unless the
            // source is shared, in which case neither pair can be matched.
            using var parents = new NativeList<int>(Allocator.Temp);
            foreach (int parent in new[] { 0, 1, 2, 3, 0, 1, 6, 7 })
            {
                parents.Add(parent);
            }

            using var triangles = new NativeArray<int3>(new[]
            {
                new int3(0, 1, 2), new int3(conflictingMatch ? 1 : 5, 4, 3),
                new int3(0, 2, 6), new int3(4, 7, 3),
                new int3(1, 6, 2), new int3(5, 3, 7),
            }, Allocator.Temp);
            using var geometryFaces = new NativeParallelMultiHashMap<int, int>(18, Allocator.Temp);
            using var wedgeFaces = new NativeParallelMultiHashMap<int, int>(18, Allocator.Temp);
            for (int face = 0; face < triangles.Length; face++)
            {
                var wedges = triangles[face];
                for (int corner = 0; corner < 3; corner++)
                {
                    int wedge = wedges[corner];
                    geometryFaces.Add(parents[wedge], face);
                    wedgeFaces.Add(wedge, face);
                }
            }
            var queue = new GeometryMergeQueue
            {
                Triangles = triangles,
                GeometryParents = parents,
                GeometryFaces = geometryFaces,
                VertexContainingTriangles = wedgeFaces,
            };
            Assert.That(queue.CountRemovedVertices(0, 1), Is.EqualTo(expected));
        }

        [Test]
        public void MergePriorityUsesCostPerRemovedVertexWithoutChangingCost()
        {
            var ordinary = new VertexMerge();
            ordinary.SetCost(3f, 0);
            var seam = new VertexMerge();
            seam.SetCost(4f, 2);
            Assert.That(ordinary.Priority, Is.EqualTo(3f));
            Assert.That(seam.Priority, Is.EqualTo(2f));
            Assert.That(seam.CompareTo(ordinary), Is.LessThan(0));
            Assert.That(seam.Cost, Is.EqualTo(4f));
        }
    }
}
