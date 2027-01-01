using System.Collections;
using System.Threading.Tasks;
using NUnit.Framework;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;

namespace Meshia.MeshSimplification.Tests
{
    public class BoundaryPreservationTests
    {
        [TestCase(0f, 1f, true)]
        [TestCase(1f, 0f, false)]
        [TestCase(float.NaN, 1f, false)]
        [TestCase(0f, float.PositiveInfinity, false)]
        [TestCase(0f, float.MaxValue, false)]
        public void TrianglePlaneProducesAQuadricOnlyWhenValid(float x, float y, bool valid)
        {
            using var vertices = new NativeArray<float3>(new[]
            {
                new float3(0, 0, 1), new float3(1, 0, 1), new float3(x, y, 1),
            }, Allocator.Temp);
            using var triangles = new NativeArray<int3>(new[] { new int3(0, 1, 2) }, Allocator.Temp);
            using var normals = new NativeArray<float3>(1, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
            using var quadrics = new NativeArray<ErrorQuadric>(1, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
            new ComputeTriangleNormalsAndErrorQuadricsJob
            {
                VertexPositionBuffer = vertices,
                Triangles = triangles,
                TriangleNormals = normals,
                TriangleErrorQuadrics = quadrics,
            }.Execute(0);

            Assert.That(normals[0], Is.EqualTo(valid ? math.forward() : float3.zero));
            Assert.That(quadrics[0].ComputeError(new float3(0, 0, 1)), Is.Zero);
            Assert.That(quadrics[0].ComputeError(float3.zero), Is.EqualTo(valid ? 1f : 0f));
        }

        [TestCase(false, false, false, -1, 1f)]
        [TestCase(true, false, false, -1, 1f)]
        [TestCase(true, false, true, -1, 1f)]
        [TestCase(true, true, false, -1, 1f)]
        [TestCase(true, false, false, 0, 1f)]
        [TestCase(true, false, false, 1, 1f)]
        [TestCase(true, false, false, 0, 0f)]
        public void BoundaryQuadricPenalizesCrossingAnOpenEdgeButNotFollowingIt(bool secondEdgeOpen, bool missingNormal, bool preserveBorders, int preservedBone, float weight)
        {
            // Triangle in the XY plane. Its edge from vertex 0 to 1 is open.
            using var vertices = new NativeArray<float3>(new[]
            {
                new float3(0, 0, 0), new float3(1, 0, 0), new float3(0, 1, 0),
            }, Allocator.Temp);
            using var triangles = new NativeArray<int3>(new[] { new int3(0, 1, 2) }, Allocator.Temp);
            using var containingTriangles = new NativeParallelMultiHashMap<int, int>(1, Allocator.Temp);
            containingTriangles.Add(0, 0);
            using var openBoundaryEdges = new NativeHashSet<int2>(2, Allocator.Temp);
            openBoundaryEdges.Add(new int2(0, 1));
            if (secondEdgeOpen)
            {
                openBoundaryEdges.Add(new int2(2, 0));
            }

            using var faceQuadrics = new NativeArray<ErrorQuadric>(new[]
            {
                new ErrorQuadric(new Unity.Mathematics.Geometry.Plane(math.forward(), float3.zero)),
            }, Allocator.Temp);
            // A zero cached normal must not contribute a boundary quadric.
            using var triangleNormals = new NativeArray<float3>(new[]
            {
                missingNormal ? float3.zero : math.forward(),
            }, Allocator.Temp);
            using var vertexQuadrics = new NativeArray<ErrorQuadric>(3, Allocator.Temp);
            using var indices = new NativeArray<uint>(new uint[] { 0, 1, 1 }, Allocator.Temp);
            using var weights = new NativeArray<float>(new[] { weight, 1f, 1f }, Allocator.Temp);
            using var mask = new NativeBitArray(2, Allocator.Temp);
            if (preservedBone >= 0)
            {
                mask.Set(preservedBone, true);
            }

            bool skipBoundary = preserveBorders || (preservedBone == 0 && weight > 0f);
            new ComputeVertexErrorQuadricsJob
            {
                VertexPositionBuffer = vertices,
                Triangles = triangles,
                VertexContainingTriangles = containingTriangles,
                OpenBoundaryEdges = openBoundaryEdges,
                VertexBlendIndicesBuffer = indices,
                VertexBlendWeightBuffer = weights,
                PreserveBorderEdgesBoneIndices = mask,
                PreserveBorderEdges = preserveBorders,
                TriangleErrorQuadrics = faceQuadrics,
                TriangleNormals = triangleNormals,
                VertexErrorQuadrics = vertexQuadrics,
            }.Execute(0);

            var quadric = vertexQuadrics[0];
            Assert.That(quadric.ComputeError(new float3(0.5f, 0, 0)), Is.EqualTo(secondEdgeOpen && !missingNormal && !skipBoundary ? 0.25f : 0f).Within(1e-6f));
            Assert.That(quadric.ComputeError(new float3(0, 0.5f, 0)), Is.EqualTo(missingNormal || skipBoundary ? 0f : 0.25f).Within(1e-6f));
            Assert.That(quadric.ComputeError(new float3(0, 0, 0.5f)), Is.EqualTo(0.25f).Within(1e-6f));
        }

        [Test]
        public async Task BoneMaskMatchesGlobalBorderProtectionAcrossEntryPoints()
        {
            var source = new Mesh
            {
                vertices = new[] { new Vector3(0, 0, 0), new Vector3(1, 0, 0),
                    new Vector3(1, 1, 0), new Vector3(0, 1, 0), new Vector3(.5f, .5f, .1f) },
                triangles = new[] { 0, 1, 4, 1, 2, 4, 2, 3, 4, 3, 0, 4 },
                bindposes = new[] { Matrix4x4.identity },
                boneWeights = System.Array.ConvertAll(new int[5], _ => new BoneWeight { weight0 = 1f }),
            };
            var expected = new Mesh();
            var sync = new Mesh();
            var batch = new Mesh();
            var asyncResult = new Mesh();
            try
            {
                var target = new MeshSimplificationTarget
                {
                    Kind = MeshSimplificationTargetKind.AbsoluteTriangleCount,
                    Value = 2,
                };
                var options = MeshSimplifierOptions.Default;
                options.PreserveBorderEdges = true;
                MeshSimplifier.Simplify(source, target, options, expected);
                Assert.That(expected.triangles.Length, Is.EqualTo(6));
                options.PreserveBorderEdges = false;
                var mask = new BitArray(1, true);
                MeshSimplifier.Simplify(source, target, options, mask, sync);
                MeshSimplifier.SimplifyBatch(new[] { (source, target, options, mask, batch) });
                await MeshSimplifier.SimplifyAsync(source, target, options, mask, asyncResult);
                foreach (var output in new[] { sync, batch, asyncResult })
                {
                    Assert.That(output.vertices, Is.EqualTo(expected.vertices));
                    Assert.That(output.triangles, Is.EqualTo(expected.triangles));
                }
            }
            finally
            {
                foreach (var mesh in new[] { source, expected, sync, batch, asyncResult })
                {
                    Object.DestroyImmediate(mesh);
                }
            }
        }
    }
}
