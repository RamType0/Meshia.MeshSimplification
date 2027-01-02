using System;
using NUnit.Framework;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Meshia.MeshSimplification.Performance
{
    public class SurfaceErrorTests
    {
        [Test]
        public void DifferentTriangulationsOfSameSurfaceHaveZeroError()
        {
            Vector3[] corners = { Vector3.zero, Vector3.right, Vector3.one - Vector3.forward, Vector3.up };
            var source = new Mesh { vertices = corners, triangles = new[] { 0, 1, 2, 0, 2, 3 } };
            var destination = new Mesh { vertices = corners, triangles = new[] { 0, 1, 3, 1, 2, 3 } };
            try
            {
                var error = SurfaceError.Measure(new[] { source }, new[] { destination });
                Assert.That(error.Rms, Is.EqualTo(0).Within(1e-12));
                Assert.That(error.SampledMax, Is.EqualTo(0).Within(1e-12));
            }
            finally
            {
                Object.DestroyImmediate(source);
                Object.DestroyImmediate(destination);
            }
        }

        [Test]
        public void BatchRmsWeightsByTriangleAreaAndPairsCorrespondingMeshes()
        {
            var small = CreateTriangle(1, 0);
            var large = CreateTriangle(2, 0);
            var shiftedLarge = CreateTriangle(2, 2);
            try
            {
                var error = SurfaceError.Measure(new[] { small, large }, new[] { small, shiftedLarge });
                Assert.That(error.Rms, Is.EqualTo(Math.Sqrt(16.0 / 5)).Within(1e-12));
                Assert.That(error.SampledMax, Is.EqualTo(2).Within(1e-12));
            }
            finally
            {
                Object.DestroyImmediate(small);
                Object.DestroyImmediate(large);
                Object.DestroyImmediate(shiftedLarge);
            }
        }

        [Test]
        public void MissingSurfaceContributesInBothComparisonOrders()
        {
            // Nine disjoint coplanar triangles exercise tree pruning and closest points outside a face.
            var vertices = new Vector3[27];
            var indices = new int[27];
            for (int i = 0; i < 9; i++)
            {
                Vector3 offset = Vector3.right * (i * 3);
                vertices[3 * i] = offset;
                vertices[3 * i + 1] = offset + Vector3.right;
                vertices[3 * i + 2] = offset + Vector3.up;
                indices[3 * i] = 3 * i;
                indices[3 * i + 1] = 3 * i + 1;
                indices[3 * i + 2] = 3 * i + 2;
            }
            var full = new Mesh { vertices = vertices, triangles = indices };
            var reduced = CreateTriangle(1, 0);
            try
            {
                var forward = SurfaceError.Measure(new[] { full }, new[] { reduced });
                var reverse = SurfaceError.Measure(new[] { reduced }, new[] { full });
                Assert.That(forward.Rms, Is.GreaterThan(0));
                Assert.That(forward.Rms, Is.EqualTo(reverse.Rms).Within(1e-12));
                Assert.That(forward.SampledMax, Is.EqualTo(Math.Sqrt(Math.Pow(23 + 2.0 / 3, 2) + 1.0 / 36)).Within(1e-12));
                Assert.That(forward.SampledMax, Is.EqualTo(reverse.SampledMax).Within(1e-12));
            }
            finally
            {
                Object.DestroyImmediate(full);
                Object.DestroyImmediate(reduced);
            }
        }

        private static Mesh CreateTriangle(float size, float z)
        {
            Vector3 offset = Vector3.forward * z;
            return new Mesh
            {
                vertices = new[] { offset, offset + Vector3.right * size, offset + Vector3.up * size },
                triangles = new[] { 0, 1, 2 },
            };
        }
    }
}
