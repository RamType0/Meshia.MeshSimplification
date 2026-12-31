using System.Collections;
using System.Collections.Generic;
using System.Threading.Tasks;
using Meshia.MeshSimplification;
using NUnit.Framework;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.TestTools;

namespace Meshia.MeshSimplification.Tests
{
    public class MeshSimplifierTests
    {
        [TestCase(false, 2)]
        [TestCase(true, 0)]
        public void GeometryPriorityCountsOnlyVerticesThatLoseAllFaces(bool conflictingMatch, int expected)
        {
            // The two edge faces use different wedges on each side unless the
            // source is shared, in which case neither pair can be matched.
            using var parents = new NativeList<int>(Allocator.Temp);
            foreach (int parent in new[] { 0, 1, 2, 3, 0, 1, 6, 7 }) parents.Add(parent);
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
                Triangles = triangles, GeometryParents = parents,
                GeometryFaces = geometryFaces, VertexContainingTriangles = wedgeFaces,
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

        [TestCase(true, true, 0)]
        [TestCase(true, false, 1)]
        [TestCase(false, true, 1)]
        public void OnlySharedGeometrySkipsOrdinaryEdgeCollection(bool stitchSeamEdges, bool hasSharedGeometry, int expectedEdgeCount)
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
                Assert.That(undirectedEdges[0], Is.EqualTo(new int2(0, 1)));
        }

        [TestCase(0, false, 5)]
        [TestCase(1, false, 4)]
        [TestCase(2, false, 4)]
        [TestCase(3, true, 7)]
        [TestCase(4, true, 6)]
        [TestCase(5, true, 3)]
        public void DuplicateFaceBoundaryProbe(int mode, bool expectedOpen, int expectedCount)
        {
            using var vertices = new NativeArray<float3>(new[]
            {
                float3.zero, new float3(1,0,0), new float3(0,1,0),
                float3.zero, new float3(1,0,0), new float3(0,-1,0),
                new float3(0,0,1),
            }, Allocator.TempJob);
            var a = new int3(0,1,2);
            var b = new int3(4,3,5);
            var list = new List<int3> { a };
            if (mode != 5) list.Add(mode == 4 ? new int3(3,4,5) : b);
            if (mode >= 1 && mode <= 3 || mode == 5) list.Add(a.yzx);
            if (mode == 0) list.Add(new int3(2,1,6)); // unrelated attached face
            if (mode == 2) list.Add(b.zxy);
            if (mode == 3) list.Add(new int3(3,4,6)); // distinct third triangle containing the shared edge
            using var triangles = new NativeArray<int3>(list.ToArray(), Allocator.TempJob);
            using var edges = new NativeHashSet<int2>(9, Allocator.TempJob);
            new CollectEdgesJob { Triangles = triangles, Edges = edges }.Execute();
            using var discarded = new NativeBitArray(7, Allocator.TempJob);
            using var border = new NativeBitArray(0, Allocator.TempJob);
            using var parents = new NativeList<int>(Allocator.TempJob);
            using var open = new NativeHashSet<int2>(9, Allocator.TempJob);
            using var indices = new NativeList<uint>(Allocator.TempJob);
            using var weights = new NativeList<float>(Allocator.TempJob);
            new BuildSeamGeometryJob
            {
                VertexPositionBuffer = vertices, VertexBlendIndicesBuffer = indices,
                VertexBlendWeightBuffer = weights, VertexIsDiscardedBits = discarded,
                VertexIsBorderEdgeBits = border, Triangles = triangles, Edges = edges,
                GeometryParents = parents, OpenBoundaryEdges = open,
            }.Schedule().Complete();

            bool firstOpen = open.Contains(new int2(0,1));
            bool secondOpen = open.Contains(mode >= 3 ? new int2(3,4) : new int2(4,3));
            Debug.Log($"BOUNDARY mode={mode} first={firstOpen} second={secondOpen} count={open.Count}");
            Assert.That(open.Contains(new int2(2,0)), Is.True, "Real opening must be retained");
            Assert.That(firstOpen, Is.EqualTo(expectedOpen));
            if (mode <= 2) Assert.That(secondOpen, Is.False);
            Assert.That(open.Count, Is.EqualTo(expectedCount));
        }

        [Test]
        public void BowTiePointContactProbe()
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
                    Kind = MeshSimplificationTargetKind.AbsoluteTriangleCount, Value = 1,
                };
                MeshSimplifier.Simplify(source, target, options, destination);
                var output = destination.triangles;
                var positions = destination.vertices;
                var uv = destination.uv;
                Debug.Log($"BOWTIE faces={output.Length / 3}");
                foreach (var index in output)
                    Debug.Log($"BOWTIE corner {positions[index].ToString("F8")} uv={uv[index]}");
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
                var initialPair = FindSharedChartPoint(first);
                target.Value = 3;
                MeshSimplifier.Simplify(source, target, options, second);
                Assert.That(second.triangles.Length, Is.EqualTo(9));
                var finalPair = FindSharedChartPoint(second);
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

        static Vector3 FindSharedChartPoint(Mesh mesh)
        {
            var positions = mesh.vertices;
            var uv = mesh.uv;
            var weights = mesh.boneWeights;
            var shared = new HashSet<Vector3>();
            for (int a = 0; a < positions.Length; a++)
                for (int b = a + 1; b < positions.Length; b++)
                {
                    if (!positions[a].Equals(positions[b]) || Mathf.Abs(uv[a].x - uv[b].x) < 2f) continue;
                    Assert.That(weights[a], Is.EqualTo(weights[b]), "Both wedges must share skinning");
                    shared.Add(positions[a]);
                }
            Assert.That(shared.Count, Is.EqualTo(1), "Only one split geometry point must remain; there is no opposing wedge edge");
            foreach (var position in shared) return position;
            return default;
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SharedSeamCollapseInterpolatesEachSideUv(bool useBarycentric)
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
                triangles = new[] { 0, 1, 2, 1, 3, 2, 5, 4, 6, 5, 6, 7, 0, 2, 6 },
                bindposes = new[] { Matrix4x4.identity, Matrix4x4.identity, Matrix4x4.identity },
                boneWeights = System.Array.ConvertAll(new[] { 0, 0, 1, 2, 0, 0, 1, 2 },
                    bone => new BoneWeight { boneIndex0 = bone, weight0 = 1f }),
            };
            var destination = new Mesh();
            try
            {
                var options = MeshSimplifierOptions.Default;
                options.StitchSeamEdges = true;
                options.UseBarycentricCoordinateInterpolation = useBarycentric;
                options.BoneWeightDifferenceCost = 100f;
                var target = new MeshSimplificationTarget
                {
                    Kind = MeshSimplificationTargetKind.AbsoluteTriangleCount, Value = 3,
                };
                MeshSimplifier.Simplify(source, target, options, destination);

                Assert.That(destination.triangles.Length, Is.EqualTo(9));
                var positions = destination.vertices;
                var uvs = destination.uv;
                var shared = FindSharedChartPoint(destination);
                var seamUvs = new List<Vector2>();
                for (int i = 0; i < positions.Length; ++i)
                    if (positions[i].Equals(shared)) seamUvs.Add(uvs[i]);
                Assert.That(seamUvs.Count, Is.EqualTo(2));
                float expectedX = useBarycentric ? shared.x : Mathf.Clamp(shared.x, 0f, 2f);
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

        [TestCase(0f, 1f, true)]
        [TestCase(1f, 0f, false)]
        [TestCase(float.NaN, 1f, false)]
        [TestCase(0f, float.PositiveInfinity, false)]
        [TestCase(0f, float.MaxValue, false)]
        public void TriangleQuadricCachesZeroWhenThePlaneIsInvalid(float x, float y, bool valid)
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

        [TestCase(true)]
        [TestCase(false)]
        public void OnlyOppositeSeamEdgesAreExcludedFromOpenBoundaries(bool oppositeWinding)
        {
            CheckSeamBoundaries(oppositeWinding, 0);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void SeamPairingUsesBoneWeightsRatherThanSlotOrder(bool sameWeights)
        {
            CheckSeamBoundaries(true, sameWeights ? 1 : 2);
        }

        static void CheckSeamBoundaries(bool oppositeWinding, int skinning)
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
            if (secondEdgeOpen) openBoundaryEdges.Add(new int2(2, 0));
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
            if (preservedBone >= 0) mask.Set(preservedBone, true);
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
        public async Task BoneMaskMatchesGlobalProtectionWhenEveryVertexUsesTheSelectedBone()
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
                    Kind = MeshSimplificationTargetKind.AbsoluteTriangleCount, Value = 2,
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
                foreach (var mesh in new[] { source, expected, sync, batch, asyncResult }) Object.DestroyImmediate(mesh);
            }
        }

        // Exercise all entry points and ensure the opt-in does not affect public calls.
        [TestCase("sync")]
        [TestCase("batch")]
        [TestCase("async")]
        public async Task MeshUtilityAccessIsExplicitAndEditorOnly(string entryPoint)
        {
            var source = Object.Instantiate(GetPrimitiveMesh(PrimitiveType.Sphere));
            Mesh destination = new();
            source.UploadMeshData(true);
            Assert.IsFalse(source.isReadable);
            var target = new MeshSimplificationTarget
            {
                Kind = MeshSimplificationTargetKind.RelativeVertexCount,
                Value = 0.5f,
            };
            var parameters = new (Mesh, MeshSimplificationTarget, MeshSimplifierOptions, BitArray, Mesh)[]
            {
                (source, target, MeshSimplifierOptions.Default, null, destination),
            };
            try
            {
                Assert.ThrowsAsync<System.InvalidOperationException>(async () => await RunPublic());
#if UNITY_EDITOR
                await RunInternal();
                Assert.Greater(destination.vertexCount, 0);
                Assert.LessOrEqual(destination.vertexCount, source.vertexCount * 0.5f);
#else
                Assert.ThrowsAsync<System.PlatformNotSupportedException>(async () => await RunInternal());
#endif
                Assert.ThrowsAsync<System.InvalidOperationException>(async () => await RunPublic());
            }
            finally
            {
                Object.Destroy(source);
                Object.Destroy(destination);
            }

            Task RunPublic()
            {
                switch (entryPoint)
                {
                    case "sync":
                        MeshSimplifier.Simplify(source, target, MeshSimplifierOptions.Default, destination);
                        return Task.CompletedTask;
                    case "batch":
                        MeshSimplifier.SimplifyBatch(parameters);
                        return Task.CompletedTask;
                    default:
                        return MeshSimplifier.SimplifyAsync(source, target, MeshSimplifierOptions.Default, destination);
                }
            }

            Task RunInternal()
            {
                switch (entryPoint)
                {
                    case "sync":
                        MeshSimplifier.Simplify(source, target, MeshSimplifierOptions.Default, null, destination, useMeshUtility: true);
                        return Task.CompletedTask;
                    case "batch":
                        MeshSimplifier.SimplifyBatch(parameters, useMeshUtility: true);
                        return Task.CompletedTask;
                    default:
                        return MeshSimplifier.SimplifyAsync(source, target, MeshSimplifierOptions.Default, null, destination, useMeshUtility: true);
                }
            }
        }

        static Mesh GetPrimitiveMesh(PrimitiveType type)
        {
            var gameObject = GameObject.CreatePrimitive(type);
            var mesh = gameObject.GetComponent<MeshFilter>().sharedMesh;
            Object.Destroy(gameObject);
            return mesh;
        }
        [TestCase(PrimitiveType.Sphere)]
        [TestCase(PrimitiveType.Capsule)]
        [TestCase(PrimitiveType.Cylinder)]
        public async Task ShouldSimplifyPrimitive(PrimitiveType type)
        {
            var mesh = GetPrimitiveMesh(type);

            MeshSimplificationTarget target = new()
            {
                Kind = MeshSimplificationTargetKind.RelativeVertexCount,
                Value = 0.5f,
            };
            Mesh simplifiedMesh = new();
            await MeshSimplifier.SimplifyAsync(mesh, target, MeshSimplifierOptions.Default, simplifiedMesh);
            Assert.LessOrEqual(simplifiedMesh.vertexCount, mesh.vertexCount * 0.5f);
            Object.Destroy(simplifiedMesh);
        }
        [TestCase(PrimitiveType.Sphere)]
        [TestCase(PrimitiveType.Capsule)]
        [TestCase(PrimitiveType.Cylinder)]
        public async Task ShouldSimplifyPrimitiveIncrementally(PrimitiveType type)
        {
            var allocator = Allocator.Persistent;
            var mesh = GetPrimitiveMesh(type);
            using var blendShapes = BlendShapeData.GetMeshBlendShapes(mesh, allocator);

            Assert.Zero(blendShapes.Length, "Primitive meshes should not have blend shapes by default.");
            var meshDataArray = Mesh.AcquireReadOnlyMeshData(mesh);
            var meshData = meshDataArray[0];

            using MeshSimplifier meshSimplifier = new(allocator);

            var load = meshSimplifier.ScheduleLoadMeshData(meshData, MeshSimplifierOptions.Default);

            while (!load.IsCompleted)
            {
                await Task.Yield();
            }

            load.Complete();

            Mesh simplifiedMesh1 = await SimplifyToTarget(new()
            {
                Kind = MeshSimplificationTargetKind.RelativeVertexCount,
                Value = 0.5f,
            });

            Assert.LessOrEqual(simplifiedMesh1.vertexCount, mesh.vertexCount * 0.5f);

            Object.Destroy(simplifiedMesh1);
            Mesh simplifiedMesh2 = await SimplifyToTarget(new()
            {
                Kind = MeshSimplificationTargetKind.RelativeVertexCount,
                Value = 0.3f,
            });

            Assert.LessOrEqual(simplifiedMesh2.vertexCount, mesh.vertexCount * 0.3f);
            Object.Destroy(simplifiedMesh2);

            async Task<Mesh> SimplifyToTarget(MeshSimplificationTarget target)
            {
                var destinationMeshDataArray = Mesh.AllocateWritableMeshData(1);
                var destinationMeshData = destinationMeshDataArray[0];

                Mesh simplifiedMesh = new();
                var simplify = meshSimplifier.ScheduleSimplify(meshData, blendShapes, target, new JobHandle());

                using NativeList<BlendShapeData> destinationBlendShapes = new(allocator);
                var write = meshSimplifier.ScheduleWriteMeshData(meshData, blendShapes, destinationMeshData, destinationBlendShapes, simplify);

                while (!write.IsCompleted)
                {
                    await Task.Yield();
                }

                write.Complete();

                Assert.Zero(destinationBlendShapes.Length, "Primitive meshes should not have blend shapes after simplification.");

                Mesh.ApplyAndDisposeWritableMeshData(destinationMeshDataArray, simplifiedMesh);
                return simplifiedMesh;
            }
        }
        [TestCase(PrimitiveType.Sphere)]
        [TestCase(PrimitiveType.Capsule)]
        [TestCase(PrimitiveType.Cylinder)]
        public async Task ShouldSimplifyPrimitiveWithDuplicatedSubMeshes(PrimitiveType type)
        {
            var mesh = Object.Instantiate(GetPrimitiveMesh(type));
            var originalSubMeshCount = mesh.subMeshCount;
            mesh.subMeshCount += 1;
            mesh.SetTriangles(mesh.GetTriangles(originalSubMeshCount - 1), originalSubMeshCount);

            MeshSimplificationTarget target = new()
            {
                Kind = MeshSimplificationTargetKind.RelativeVertexCount,
                Value = 0.5f,
            };
            Mesh simplifiedMesh = new();
            await MeshSimplifier.SimplifyAsync(mesh, target, MeshSimplifierOptions.Default, simplifiedMesh);
            Debug.Log($"DUPLICATE_FACES {type}: vertices {mesh.vertexCount}->{simplifiedMesh.vertexCount}; triangles {mesh.triangles.Length / 3}->{simplifiedMesh.triangles.Length / 3}");
            Assert.LessOrEqual(simplifiedMesh.vertexCount, mesh.vertexCount * 0.5f);
            Object.Destroy(mesh);
            Object.Destroy(simplifiedMesh);
        }
    }

}
