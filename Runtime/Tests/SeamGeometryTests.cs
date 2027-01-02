using System.Collections.Generic;
using NUnit.Framework;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

namespace Meshia.MeshSimplification.Tests
{
    public class SeamGeometryTests
    {
        [TestCase(true, true, 0)]
        [TestCase(true, false, 1)]
        [TestCase(false, true, 1)]
        public void SeamStitchingSkipsOrdinaryEdgeCollectionOnlyWithSharedGeometry(bool stitchSeamEdges, bool hasSharedGeometry, int expectedEdgeCount)
        {
            using var directedEdges = new NativeHashSet<int2>(2, Allocator.TempJob);
            directedEdges.Add(new int2(0, 1));
            directedEdges.Add(new int2(1, 0));
            using var geometryParents = new NativeList<int>(3, Allocator.TempJob);
            geometryParents.Add(0);
            geometryParents.Add(1);
            geometryParents.Add(hasSharedGeometry ? 0 : 2);
            using var usesSharedGeometry = new NativeReference<bool>(Allocator.TempJob);
            using var undirectedEdges = new NativeList<int2>(Allocator.TempJob);

            new CollectUndirectedEdgesJob
            {
                DirectedEdges = directedEdges,
                GeometryParents = geometryParents,
                StitchSeamEdges = stitchSeamEdges,
                UsesSharedGeometry = usesSharedGeometry,
                UndirectedEdges = undirectedEdges,
            }.Schedule().Complete();

            Assert.That(usesSharedGeometry.Value, Is.EqualTo(stitchSeamEdges && hasSharedGeometry));
            Assert.That(undirectedEdges.Length, Is.EqualTo(expectedEdgeCount));
            if (expectedEdgeCount != 0)
            {
                Assert.That(undirectedEdges[0], Is.EqualTo(new int2(0, 1)));
            }
        }

        [TestCase(0, false, 5, TestName = "SeamClassification_UnrelatedAttachedFace")]
        [TestCase(1, false, 4, TestName = "SeamClassification_DuplicateFaceOnOneSide")]
        [TestCase(2, true, 7, TestName = "SeamClassification_ThirdFaceSharingSeamEdge")]
        [TestCase(3, true, 6, TestName = "SeamClassification_SameDirectionEdges")]
        [TestCase(4, true, 3, TestName = "SeamClassification_DuplicateFaceWithoutPartner")]
        public void SeamClassificationDistinguishesPairedEdgesFromOpenBoundaries(int faceConfiguration, bool expectedSeamEdgeOpen, int expectedOpenEdgeCount)
        {
            using var vertices = new NativeArray<float3>(new[]
            {
                float3.zero, new float3(1,0,0), new float3(0,1,0),
                float3.zero, new float3(1,0,0), new float3(0,-1,0),
                new float3(0,0,1),
            }, Allocator.TempJob);
            var firstFace = new int3(0, 1, 2);
            var oppositeWindingFace = new int3(4, 3, 5);
            var faceList = new List<int3> { firstFace };
            if (faceConfiguration != 4)
            {
                faceList.Add(faceConfiguration == 3 ? new int3(3, 4, 5) : oppositeWindingFace);
            }

            if (faceConfiguration is 1 or 2 or 4)
            {
                faceList.Add(firstFace.yzx);
            }

            if (faceConfiguration == 0)
            {
                faceList.Add(new int3(2, 1, 6)); // unrelated attached face
            }

            if (faceConfiguration == 2)
            {
                faceList.Add(new int3(3, 4, 6)); // distinct third triangle containing the shared edge
            }

            using var triangles = new NativeArray<int3>(faceList.ToArray(), Allocator.TempJob);
            using var edges = new NativeHashSet<int2>(9, Allocator.TempJob);
            new CollectEdgesJob { Triangles = triangles, Edges = edges }.Execute();
            using var discarded = new NativeBitArray(7, Allocator.TempJob);
            using var border = new NativeBitArray(0, Allocator.TempJob);
            using var parents = new NativeList<int>(Allocator.TempJob);
            using var openBoundaryEdges = new NativeHashSet<int2>(9, Allocator.TempJob);
            using var indices = new NativeList<uint>(Allocator.TempJob);
            using var weights = new NativeList<float>(Allocator.TempJob);
            new BuildSeamGeometryJob
            {
                VertexPositionBuffer = vertices,
                VertexBlendIndicesBuffer = indices,
                VertexBlendWeightBuffer = weights,
                VertexIsDiscardedBits = discarded,
                VertexIsBorderEdgeBits = border,
                Triangles = triangles,
                Edges = edges,
                GeometryParents = parents,
                OpenBoundaryEdges = openBoundaryEdges,
            }.Schedule().Complete();

            bool firstSeamEdgeOpen = openBoundaryEdges.Contains(new int2(0, 1));
            Assert.That(openBoundaryEdges.Contains(new int2(2, 0)), Is.True, "Real opening must be retained");
            Assert.That(firstSeamEdgeOpen, Is.EqualTo(expectedSeamEdgeOpen));
            if (faceConfiguration <= 1)
            {
                Assert.That(openBoundaryEdges.Contains(new int2(4, 3)), Is.False);
            }

            Assert.That(openBoundaryEdges.Count, Is.EqualTo(expectedOpenEdgeCount));
        }

        [Test]
        public void SimplificationReachesTriangleTargetForPointTouchingFaces()
        {
            var source = new Mesh
            {
                vertices = new[]
                {
                    Vector3.zero, new Vector3(-0.01f, 0, 0), new Vector3(-1, 1, 0),
                    Vector3.zero, new Vector3(10, -10, 0), new Vector3(10, 10, 0),
                },
                triangles = new[] { 0, 2, 1, 3, 4, 5 },
                uv = new[] { Vector2.zero, Vector2.right, Vector2.up,
                    new Vector2(2, 2), new Vector2(3, 2), new Vector2(2, 3) },
            };
            var destination = new Mesh();
            try
            {
                var options = MeshSimplifierOptions.Default;
                options.StitchSeamEdges = true;
                var target = new MeshSimplificationTarget
                {
                    Kind = MeshSimplificationTargetKind.AbsoluteTriangleCount,
                    Value = 1,
                };
                MeshSimplifier.Simplify(source, target, options, destination);
                var output = destination.triangles;
                var positions = destination.vertices;
                var uv = destination.uv;
                Debug.Log($"BOWTIE faces={output.Length / 3}");
                foreach (var index in output)
                {
                    Debug.Log($"BOWTIE corner {positions[index].ToString("F8")} uv={uv[index]}");
                }

                Assert.That(output.Length, Is.EqualTo(3));
            }
            finally
            {
                Object.DestroyImmediate(source);
                Object.DestroyImmediate(destination);
            }
        }

        [Test]
        public void UnmatchedWedgeExtrapolatesOutsideItsFace()
        {
            var displacement = new float3(-2f, 0.5f, 0.25f);
            Assert.That(SimplifyJob.TryGetWedgeExtrapolation(
                new float3(1, 0, 0), new float3(0, 1, 0), displacement,
                out float score, out float2 weights), Is.True);
            Assert.That(score, Is.EqualTo(0.25f));
            Assert.That(weights, Is.EqualTo(new float2(-2f, 0.5f)));
            Assert.That(SimplifyJob.TryGetWedgeExtrapolation(
                new float3(1, 0, 0), new float3(0, 0, 1), displacement,
                out float tiltedScore, out _), Is.True);
            Assert.That(tiltedScore, Is.GreaterThan(score));
            Assert.That(SimplifyJob.TryGetWedgeExtrapolation(
                new float3(1, 0, 0), new float3(2, 0, 0), displacement,
                out _, out _), Is.False);
        }

        [TestCase(-2f)]
        [TestCase(2f)]
        public void UnmatchedWedgeExtrapolatesAlongMostParallelEdge(float x)
        {
            var displacement = new float3(x, 0.5f, 0f);
            Assert.That(SimplifyJob.TryGetWedgeEdgeExtrapolation(
                new float3(1, 0, 0), displacement, out float score, out float factor), Is.True);
            Assert.That(factor, Is.EqualTo(x));
            Assert.That(SimplifyJob.TryGetWedgeEdgeExtrapolation(
                new float3(0, 10, 0), displacement, out float otherScore, out _), Is.True);
            Assert.That(otherScore, Is.LessThan(score));
            Assert.That(SimplifyJob.TryGetWedgeEdgeExtrapolation(
                float3.zero, displacement, out _, out _), Is.False);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SharedSeamGeometryCanCollapseAgainWithoutAMatchingWedgeEdge(bool useBarycentric)
        {
            var source = new Mesh
            {
                vertices = new[]
                {
                    new Vector3(0, 0, 0), new Vector3(2, 0, 0), new Vector3(-1, 1, 0), new Vector3(2, 1, 0),
                    new Vector3(0, 0, 0), new Vector3(2, 0, 0), new Vector3(-1, -1, 0), new Vector3(2, -1, 0),
                    new Vector3(3, 0, 0),
                },
                uv = new[]
                {
                    new Vector2(0, 0), new Vector2(2, 0), new Vector2(-1, 1), new Vector2(2, 1),
                    new Vector2(4, 0), new Vector2(6, 0), new Vector2(3, -1), new Vector2(6, -1),
                    new Vector2(3, 0),
                },
                triangles = new[] { 0, 1, 2, 1, 3, 2, 5, 4, 6, 5, 6, 7, 0, 2, 6, 1, 8, 3 },
                bindposes = new[] { Matrix4x4.identity, Matrix4x4.identity, Matrix4x4.identity, Matrix4x4.identity },
                boneWeights = System.Array.ConvertAll(new[] { 0, 0, 1, 2, 0, 0, 1, 2, 3 },
                    bone => new BoneWeight { boneIndex0 = bone, weight0 = 1f }),
            };
            var skin = source.boneWeights;
            skin[6] = new BoneWeight { boneIndex0 = 3, weight0 = 1f };
            skin[8] = new BoneWeight { boneIndex0 = 0, weight0 = 0.5f, boneIndex1 = 1, weight1 = 0.5f };
            source.boneWeights = skin;
            var first = new Mesh();
            var second = new Mesh();
            var incremental = new Mesh();
            try
            {
                var options = MeshSimplifierOptions.Default;
                options.UseBarycentricCoordinateInterpolation = useBarycentric;
                options.BoneWeightDifferenceCost = 100f;
                var target = new MeshSimplificationTarget { Kind = MeshSimplificationTargetKind.AbsoluteTriangleCount, Value = 4 };
                MeshSimplifier.Simplify(source, target, options, first);
                Assert.That(first.triangles.Length, Is.EqualTo(12));
                var initialPair = AssertAndFindSingleSkinnedUvSeamPoint(first);
                target.Value = 3;
                MeshSimplifier.Simplify(source, target, options, second);
                Assert.That(second.triangles.Length, Is.EqualTo(9));
                var finalPair = AssertAndFindSingleSkinnedUvSeamPoint(second);
                Assert.That(finalPair, Is.Not.EqualTo(initialPair), "The shared geometry must be able to move on the second collapse");

                using var meshDataArray = Mesh.AcquireReadOnlyMeshData(source);
                var meshData = meshDataArray[0];
                using var blendShapes = new NativeList<BlendShapeData>(Allocator.TempJob);
                var simplifier = new MeshSimplifier(Allocator.TempJob);
                try
                {
                    var load = simplifier.ScheduleLoadMeshData(meshData, options);
                    target.Value = 4;
                    var firstStep = simplifier.ScheduleSimplify(meshData, blendShapes, target, load);
                    target.Value = 3;
                    var secondStep = simplifier.ScheduleSimplify(meshData, blendShapes, target, firstStep);
                    WriteResult(secondStep);
                    AssertMatches(second);

                    // Reloading the same input must reset the cached seam state.
                    load = simplifier.ScheduleLoadMeshData(meshData, options);
                    target.Value = 4;
                    WriteResult(simplifier.ScheduleSimplify(meshData, blendShapes, target, load));
                    AssertMatches(first);
                }
                finally
                {
                    simplifier.Dispose();
                }

                void WriteResult(JobHandle dependency)
                {
                    var output = Mesh.AllocateWritableMeshData(1);
                    using var outputShapes = new NativeList<BlendShapeData>(Allocator.TempJob);
                    simplifier.ScheduleWriteMeshData(meshData, blendShapes, output[0], outputShapes, dependency).Complete();
                    Mesh.ApplyAndDisposeWritableMeshData(output, incremental);
                    incremental.bindposes = source.bindposes;
                }

                void AssertMatches(Mesh expected)
                {
                    Assert.That(incremental.triangles, Is.EqualTo(expected.triangles));
                    Assert.That(incremental.vertices, Is.EqualTo(expected.vertices));
                    Assert.That(incremental.uv, Is.EqualTo(expected.uv));
                    Assert.That(incremental.boneWeights, Is.EqualTo(expected.boneWeights));
                }
            }
            finally
            {
                Object.DestroyImmediate(source);
                Object.DestroyImmediate(first);
                Object.DestroyImmediate(second);
                Object.DestroyImmediate(incremental);
            }
        }

        /// <summary>Asserts that one split UV seam point remains and both wedges share skinning.</summary>
        static Vector3 AssertAndFindSingleSkinnedUvSeamPoint(Mesh mesh)
        {
            var positions = mesh.vertices;
            var uv = mesh.uv;
            var weights = mesh.boneWeights;
            var shared = new HashSet<Vector3>();
            for (int a = 0; a < positions.Length; a++)
            {
                for (int b = a + 1; b < positions.Length; b++)
                {
                    if (!positions[a].Equals(positions[b]) || Mathf.Abs(uv[a].x - uv[b].x) < 2f)
                    {
                        continue;
                    }

                    Assert.That(weights[a], Is.EqualTo(weights[b]), "Both wedges must share skinning");
                    shared.Add(positions[a]);
                }
            }

            Assert.That(shared.Count, Is.EqualTo(1), "Only one split geometry point must remain; there is no opposing wedge edge");
            foreach (var position in shared)
            {
                return position;
            }

            return default;
        }

        [TestCase(false, 0f)]
        [TestCase(true, 0f)]
        [TestCase(false, 1f)]
        public void SharedSeamCollapseInterpolatesEachSideUv(bool useBarycentric, float uvWeight)
        {
            var source = new Mesh
            {
                vertices = new[]
                {
                    new Vector3(0, 0, 0), new Vector3(2, 0, 0), new Vector3(-1, 1, 0), new Vector3(2, 1, 0),
                    new Vector3(0, 0, 0), new Vector3(2, 0, 0), new Vector3(-1, -1, 0), new Vector3(2, -1, 0),
                },
                uv = new[]
                {
                    new Vector2(0, 0), new Vector2(2, 0), new Vector2(-1, 1), new Vector2(2, 1),
                    new Vector2(4, 0), new Vector2(6, 0), new Vector2(3, -1), new Vector2(6, -1),
                },
                colors = System.Array.ConvertAll(new[] { .2f, .2f, .2f, .2f, .8f, .8f, .8f, .8f },
                    alpha => new Color(.1f, .3f, .5f, alpha)),
                triangles = new[] { 0, 1, 2, 1, 3, 2, 5, 4, 6, 5, 6, 7, 0, 2, 6 },
                bindposes = new[] { Matrix4x4.identity, Matrix4x4.identity, Matrix4x4.identity },
                boneWeights = System.Array.ConvertAll(new[] { 0, 0, 1, 2, 0, 0, 1, 2 },
                    bone => new BoneWeight { boneIndex0 = bone, weight0 = 1f }),
            };
            source.SetUVs(7, System.Array.ConvertAll(source.uv, uv => new Vector4(uv.x, uv.y, 2f, 3f)));
            var destination = new Mesh();
            try
            {
                var options = MeshSimplifierOptions.Default;
                options.StitchSeamEdges = true;
                options.UseBarycentricCoordinateInterpolation = useBarycentric;
                options.BoneWeightDifferenceCost = 100f;
                options.UV0QuadricWeight = uvWeight;
                options.UV7QuadricWeight = 2f * uvWeight;
                options.ColorQuadricWeight = uvWeight;
                var target = new MeshSimplificationTarget
                {
                    Kind = MeshSimplificationTargetKind.AbsoluteTriangleCount,
                    Value = 3,
                };
                MeshSimplifier.Simplify(source, target, options, destination);

                Assert.That(destination.triangles.Length, Is.EqualTo(9));
                var positions = destination.vertices;
                var uvs = destination.uv;
                var shared = AssertAndFindSingleSkinnedUvSeamPoint(destination);
                var seamUvs = new List<Vector2>();
                var extraUvs = new List<Vector4>();
                destination.GetUVs(7, extraUvs);
                var colors = destination.colors;
                Assert.That(destination.GetVertexAttributeDimension(UnityEngine.Rendering.VertexAttribute.TexCoord7), Is.EqualTo(4));
                for (int i = 0; i < positions.Length; ++i)
                {
                    if (positions[i].Equals(shared))
                    {
                        seamUvs.Add(uvs[i]);
                        Assert.That(extraUvs[i].x, Is.EqualTo(uvs[i].x).Within(1e-5f));
                        Assert.That(extraUvs[i].z, Is.EqualTo(2f).Within(1e-5f));
                        Assert.That(extraUvs[i].w, Is.EqualTo(3f).Within(1e-5f));
                        Assert.That(colors[i].a, Is.EqualTo(uvs[i].x < 3f ? .2f : .8f).Within(1e-5f));
                    }
                }

                Assert.That(seamUvs.Count, Is.EqualTo(2));
                float expectedX = useBarycentric || uvWeight > 0f ? shared.x : Mathf.Clamp(shared.x, 0f, 2f);
                float minX = Mathf.Min(seamUvs[0].x, seamUvs[1].x);
                Assert.That(minX, Is.EqualTo(expectedX).Within(1e-5f));
                Assert.That(Mathf.Abs(seamUvs[0].x - seamUvs[1].x), Is.EqualTo(4f).Within(1e-5f));
            }
            finally
            {
                Object.DestroyImmediate(destination);
                Object.DestroyImmediate(source);
            }
        }

        [TestCase(1, 1, 0)]
        [TestCase(1, 0, 0)]
        [TestCase(1, 0, 1)]
        public void RepeatedIndexFacesDoNotHideOpenBoundaryEdges(int x, int y, int z)
        {
            var mesh = new Mesh
            {
                vertices = new[] { Vector3.zero, Vector3.right, Vector3.up },
            };
            try
            {
                using var meshData = Mesh.AcquireReadOnlyMeshData(mesh);
                using var triangles = new NativeArray<int3>(new[] { new int3(0, 1, 2), new int3(x, y, z) }, Allocator.Temp);
                using var edges = new NativeHashSet<int2>(6, Allocator.Temp);
                using var open = new NativeHashSet<int2>(6, Allocator.Temp);
                using var border = new NativeBitArray(0, Allocator.Temp);
                new CollectEdgesJob { Triangles = triangles, Edges = edges }.Execute();
                new MarkBorderEdgeVerticesJob
                {
                    Mesh = meshData[0],
                    Edges = edges,
                    OpenBoundaryEdges = open,
                    VertexIsBorderEdgeBits = border,
                }.Execute();

                Assert.That(edges.Count, Is.EqualTo(3));
                Assert.That(open.Count, Is.EqualTo(3));
                Assert.That(open.Contains(new int2(0, 1)), Is.True);
            }
            finally
            {
                Object.DestroyImmediate(mesh);
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        public void OnlyOppositeSeamEdgesAreExcludedFromOpenBoundaries(bool oppositeWinding)
        {
            AssertSeamPairingAndOpenBoundaries(oppositeWinding, 0);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void SeamPairingUsesBoneWeightsRatherThanSlotOrder(bool sameWeights)
        {
            AssertSeamPairingAndOpenBoundaries(true, sameWeights ? 1 : 2);
        }

        /// <summary>Checks that pairing removes only the matched edge from the open boundary.</summary>
        static void AssertSeamPairingAndOpenBoundaries(bool oppositeWinding, int skinning)
        {
            using var vertices = new NativeArray<float3>(new[]
            {
                new float3(0, 0, 0), new float3(1, 0, 0), new float3(0, 1, 0),
                new float3(0, 0, 0), new float3(1, 0, 0), new float3(0, -1, 0),
            }, Allocator.Temp);
            using var triangles = new NativeArray<int3>(new[]
            {
                new int3(0, 1, 2), oppositeWinding ? new int3(4, 3, 5) : new int3(3, 4, 5),
            }, Allocator.Temp);
            using var edges = new NativeHashSet<int2>(6, Allocator.Temp);
            new CollectEdgesJob { Triangles = triangles, Edges = edges }.Execute();

            using var discarded = new NativeBitArray(6, Allocator.Temp);
            using var border = new NativeBitArray(0, Allocator.Temp);
            using var parents = new NativeList<int>(Allocator.Temp);
            using var open = new NativeHashSet<int2>(6, Allocator.Temp);
            using var boneIndices = new NativeList<uint>(Allocator.Temp);
            using var boneWeights = new NativeList<float>(Allocator.Temp);
            if (skinning != 0)
            {
                for (int vertex = 0; vertex < 6; ++vertex)
                {
                    bool swap = vertex >= 3;
                    boneIndices.Add(swap ? (skinning == 2 && vertex == 3 ? 2u : 1u) : 0u);
                    boneIndices.Add(swap ? 0u : 1u);
                    boneWeights.Add(swap ? .25f : .75f);
                    boneWeights.Add(swap ? .75f : .25f);
                }
            }
            bool pairedEdge = oppositeWinding && skinning != 2;
            new BuildSeamGeometryJob
            {
                VertexPositionBuffer = vertices,
                VertexBlendIndicesBuffer = boneIndices,
                VertexBlendWeightBuffer = boneWeights,
                VertexIsDiscardedBits = discarded,
                VertexIsBorderEdgeBits = border,
                Triangles = triangles,
                Edges = edges,
                GeometryParents = parents,
                OpenBoundaryEdges = open,
            }.Execute();

            Assert.That(parents[3], Is.EqualTo(skinning != 2 ? 0 : 3));
            Assert.That(parents[4], Is.EqualTo(1));
            Assert.That(open.Count, Is.EqualTo(pairedEdge ? 4 : 6));
            Assert.That(open.Contains(new int2(0, 1)), Is.EqualTo(!pairedEdge));
            Assert.That(open.Contains(new int2(1, 2)), Is.True);
            Assert.That(border.CountBits(0, 6), Is.EqualTo(6), "All vertices also touch an unmatched edge.");
        }

        [Test]
        public void ThreeWedgesCanShareOneGeometryVertexAtAChartJunction()
        {
            using var vertices = new NativeArray<float3>(new[]
            {
                float3.zero, new float3(1, 0, 0), new float3(0, 1, 0),
                float3.zero, new float3(-1, -1, 0),
                float3.zero,
            }, Allocator.Temp);
            using var triangles = new NativeArray<int3>(new[]
            {
                new int3(0, 1, 2), new int3(3, 2, 4), new int3(5, 4, 1),
            }, Allocator.Temp);
            using var edges = new NativeHashSet<int2>(9, Allocator.Temp);
            new CollectEdgesJob { Triangles = triangles, Edges = edges }.Execute();
            using var discarded = new NativeBitArray(6, Allocator.Temp);
            using var border = new NativeBitArray(0, Allocator.Temp);
            using var open = new NativeHashSet<int2>(3, Allocator.Temp);
            using var parents = new NativeList<int>(Allocator.Temp);
            using var indices = new NativeList<uint>(Allocator.Temp);
            using var weights = new NativeList<float>(Allocator.Temp);
            new BuildSeamGeometryJob
            {
                VertexPositionBuffer = vertices,
                VertexBlendIndicesBuffer = indices,
                VertexBlendWeightBuffer = weights,
                VertexIsDiscardedBits = discarded,
                VertexIsBorderEdgeBits = border,
                Triangles = triangles,
                Edges = edges,
                GeometryParents = parents,
                OpenBoundaryEdges = open,
            }.Execute();

            Assert.That(parents[3], Is.EqualTo(0));
            Assert.That(parents[5], Is.EqualTo(0));
            Assert.That(open.Count, Is.EqualTo(3));
            Assert.That(border.IsSet(0) || border.IsSet(3) || border.IsSet(5), Is.False);
        }
    }
}
