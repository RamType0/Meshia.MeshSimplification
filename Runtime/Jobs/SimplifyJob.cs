using System;
using Unity.Burst;
using Unity.Burst.CompilerServices;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;
using Unity.Mathematics.Geometry;
using Unity.Profiling;
using UnityEngine;
namespace Meshia.MeshSimplification
{
    [BurstCompile(DisableSafetyChecks = true, OptimizeFor = OptimizeFor.Performance)]
    struct SimplifyJob : IJob
    {
        [BurstCompile]
        internal static class ProfilerMarkers
        {
            public static readonly ProfilerMarker MergeVertexAttributeData = new(nameof(MergeVertexAttributeData));
            public static readonly ProfilerMarker ResolveMergedVertexReferences = new(nameof(ResolveMergedVertexReferences));
            public static readonly ProfilerMarker CollectMergedVertexContainingTriangles = new(nameof(CollectMergedVertexContainingTriangles));
            public static readonly ProfilerMarker RecomputeMerges = new(nameof(RecomputeMerges));
            public static readonly ProfilerMarker ApplyMerge = new(nameof(ApplyMerge));
            public static readonly ProfilerMarker DiscardNonReferencedVertices = new(nameof(DiscardNonReferencedVertices));
        }
        public NativeArray<float3> VertexPositionBuffer;
        public NativeArray<float4> VertexNormalBuffer;
        public NativeArray<float4> VertexTangentBuffer;
        public NativeArray<float4> VertexColorBuffer;
        public NativeArray<float4> VertexTexCoord0Buffer;
        public NativeArray<float4> VertexTexCoord1Buffer;
        public NativeArray<float4> VertexTexCoord2Buffer;
        public NativeArray<float4> VertexTexCoord3Buffer;
        public NativeArray<float4> VertexTexCoord4Buffer;
        public NativeArray<float4> VertexTexCoord5Buffer;
        public NativeArray<float4> VertexTexCoord6Buffer;
        public NativeArray<float4> VertexTexCoord7Buffer;

        public NativeArray<float> VertexBlendWeightBuffer;
        public NativeArray<uint> VertexBlendIndicesBuffer;

        public NativeArray<uint> VertexContainingSubMeshIndices;


        public NativeList<BlendShapeData> BlendShapes;

        public NativeArray<int3> Triangles;
        public NativeArray<int> VertexVersions;
        public NativeArray<ErrorQuadric> VertexErrorQuadrics;
        public NativeParallelMultiHashMap<int, int> VertexContainingTriangles;
        public NativeParallelMultiHashMap<int, int> VertexMergeOpponentVertices;
        public NativeBitArray VertexIsBorderEdgeBits;
        public NativeMinPriorityQueue<VertexMerge> VertexMerges;
        public MeshSimplifierOptions Options;

        public NativeBitArray DiscardedVertex;

        public NativeBitArray DiscardedTriangle;
        public NativeBitArray PreserveBorderEdgesBoneIndices;

        public NativeArray<float3> TriangleNormals;
        public NativeHashSet<int2> SmartLinks;
        [ReadOnly]

        public Mesh.MeshData Mesh;

        public MeshSimplificationTarget SimplificationTarget;
        // Scratch owned by Execute; -1 = ordinary, -2 = ambiguous/locked.
        private UnsafeList<int> SeamVertexPartners;
        private int VertexCount;
        private int TriangleCount;
        MergeFactory MergeFactory => new()
        {
            VertexPositionBuffer = VertexPositionBuffer,
            VertexBlendIndicesBuffer = VertexBlendIndicesBuffer,
            VertexErrorQuadrics = VertexErrorQuadrics,
            TriangleNormals = TriangleNormals,
            VertexContainingTriangles = VertexContainingTriangles,

            VertexIsBorderEdgeBits = VertexIsBorderEdgeBits,
            PreserveBorderEdgesBoneIndices = PreserveBorderEdgesBoneIndices,
            PreserveBorderEdges = Options.PreserveBorderEdges,
            PreserveSurfaceCurvature = Options.PreserveSurfaceCurvature,
            VertexBlendWeightBuffer = VertexBlendWeightBuffer,
            BoneWeightDifferenceCost = Options.BoneWeightDifferenceCost,

        };

        public void Execute()
        {
            if (Options.SynchronizeSeamCollapses)
                InitializeSeamVertexPartners();
            try
            {
                Simplify();
            }
            finally
            {
                if (SeamVertexPartners.IsCreated)
                    SeamVertexPartners.Dispose();
            }
        }

        void Simplify()
        {
            VertexCount = DiscardedVertex.Length - DiscardedVertex.CountBits(0, DiscardedVertex.Length);
            TriangleCount = DiscardedTriangle.Length - DiscardedTriangle.CountBits(0, DiscardedTriangle.Length);
            switch (SimplificationTarget.Kind)
            {
                case MeshSimplificationTargetKind.RelativeVertexCount:
                    {
                        var targetVertexCount = (int)(Mesh.vertexCount * SimplificationTarget.Value);
                        while (targetVertexCount < VertexCount && VertexMerges.TryDequeue(out var merge))
                        {
                            if (IsValidMerge(merge))
                            {
                                ApplyCandidate(merge);
                            }
                        }
                    }
                    break;
                case MeshSimplificationTargetKind.AbsoluteVertexCount:
                    {
                        var targetVertexCount = (int)SimplificationTarget.Value;
                        while (targetVertexCount < VertexCount && VertexMerges.TryDequeue(out var merge))
                        {
                            if (IsValidMerge(merge))
                            {
                                ApplyCandidate(merge);
                            }
                        }
                    }
                    break;
                case MeshSimplificationTargetKind.ScaledTotalError:
                    {

                        var vertexPositions = Mesh.GetVertexPositions();

                        MinMaxAABB bounds = new()
                        {
                            Max = float.NegativeInfinity,
                            Min = float.PositiveInfinity,
                        };

                        for (int vertexIndex = 0; vertexIndex < vertexPositions.Length; vertexIndex++)
                        {
                            if (DiscardedVertex.IsSet(vertexIndex))
                            {
                                continue;
                            }
                            bounds.Encapsulate(vertexPositions[vertexIndex]);
                        }

                        if (!bounds.IsValid)
                        {
                            return;
                        }

                        var boundsScale = math.lengthsq(bounds.Extents);
                        var vertexCountScale = Mesh.vertexCount;
                        var maxTotalError = SimplificationTarget.Value * boundsScale * vertexCountScale;
                        var totalError = 0f;

                        while (VertexMerges.TryPeek(out var merge) && totalError + merge.Cost < maxTotalError)
                        {
                            VertexMerges.Dequeue();
                            if (IsValidMerge(merge))
                            {
                                ApplyCandidate(merge);
                                totalError += merge.Cost;
                            }
                        }
                    }
                    break;
                case MeshSimplificationTargetKind.AbsoluteTotalError:
                    {
                        var maxTotalError = SimplificationTarget.Value;
                        var totalError = 0f;

                        while (VertexMerges.TryPeek(out var merge) && totalError + merge.Cost < maxTotalError)
                        {
                            VertexMerges.Dequeue();
                            if (IsValidMerge(merge))
                            {
                                ApplyCandidate(merge);
                                totalError += merge.Cost;
                            }
                        }
                    }
                    break;

                case MeshSimplificationTargetKind.RelativeTriangleCount:
                    {
                        var targetTriangleCount = (int)(Triangles.Length * SimplificationTarget.Value);
                        while (targetTriangleCount < TriangleCount && VertexMerges.TryDequeue(out var merge))
                        {
                            if (IsValidMerge(merge))
                            {
                                ApplyCandidate(merge);
                            }
                        }
                    }
                    break;
                case MeshSimplificationTargetKind.AbsoluteTriangleCount:
                    {
                        var targetTriangleCount = (int)SimplificationTarget.Value;
                        while (targetTriangleCount < TriangleCount && VertexMerges.TryDequeue(out var merge))
                        {
                            if (IsValidMerge(merge))
                            {
                                ApplyCandidate(merge);
                            }
                        }
                    }
                    break;
            }
        }

        void InitializeSeamVertexPartners()
        {
            int count = VertexPositionBuffer.Length;
            SeamVertexPartners = new UnsafeList<int>(count, Allocator.Temp);
            SeamVertexPartners.Resize(count);
            using var first = new NativeHashMap<float3, int>(count, Allocator.Temp);
            for (int i = 0; i < count; ++i)
            {
                SeamVertexPartners[i] = -1;
                if (IsDiscardedVertex(i) || !VertexIsBorderEdgeBits.IsSet(i))
                    continue;
                var position = VertexPositionBuffer[i];
                if (!math.all(math.isfinite(position)) || first.TryAdd(position, i))
                    continue;
                int j = first[position];
                int previous = SeamVertexPartners[j];
                if (previous == -1)
                {
                    SeamVertexPartners[j] = i;
                    SeamVertexPartners[i] = j;
                }
                else
                {
                    if (previous >= 0) SeamVertexPartners[previous] = -2;
                    SeamVertexPartners[j] = SeamVertexPartners[i] = -2;
                }
            }
        }

        readonly bool IsSeamVertex(int v) => SeamVertexPartners.IsCreated && SeamVertexPartners[v] != -1;

        // A seam vertex must not disappear as a side effect of removing incident faces.
        readonly bool PreservesOtherSeamVertices(int a, int b)
        {
            foreach (int t in VertexContainingTriangles.GetValuesForKey(a))
            {
                var tri = Triangles[t];
                if (!math.any(tri == b)) continue;
                for (int i = 0; i < 3; ++i)
                {
                    int v = tri[i];
                    if (v == a || v == b || !IsSeamVertex(v)) continue;
                    bool remains = false;
                    foreach (int other in VertexContainingTriangles.GetValuesForKey(v))
                    {
                        var face = Triangles[other];
                        if (!(math.any(face == a) && math.any(face == b)))
                        {
                            remains = true;
                            break;
                        }
                    }
                    if (!remains) return false;
                }
            }
            return true;
        }

        readonly bool EqualDeformation(int a, int b)
        {
            int stride = VertexBlendIndicesBuffer.Length / VertexPositionBuffer.Length;
            for (int i = 0; i < stride; ++i)
            {
                int x = a * stride + i, y = b * stride + i;
                if (VertexBlendWeightBuffer[x] != VertexBlendWeightBuffer[y] ||
                    (VertexBlendWeightBuffer[x] != 0 && VertexBlendIndicesBuffer[x] != VertexBlendIndicesBuffer[y]))
                    return false;
            }
            foreach (var shape in BlendShapes)
                foreach (var frame in shape.Frames)
                    if (math.any(frame.DeltaVertices[a] != frame.DeltaVertices[b])) return false;
            return true;
        }

        // Verify current boundary orientation and the one-common-neighbor link condition.
        readonly int BoundaryDirection(int a, int b, int c, int d)
        {
            int direction = 0, opposite = -1;
            foreach (int t in VertexContainingTriangles.GetValuesForKey(a))
            {
                var tri = Triangles[t];
                if (math.any(tri == c) || math.any(tri == d)) return 0;
                for (int i = 0; i < 3; ++i)
                {
                    if (tri[i] != a) continue;
                    if (tri[(i + 1) % 3] == b || tri[(i + 2) % 3] == b)
                    {
                        if (direction != 0) return 0;
                        direction = tri[(i + 1) % 3] == b ? 1 : -1;
                        opposite = tri[(i + (direction == 1 ? 2 : 1)) % 3];
                    }
                }
            }
            if (direction == 0) return 0;
            foreach (int t in VertexContainingTriangles.GetValuesForKey(b))
            {
                var tri = Triangles[t];
                if (math.any(tri == c) || math.any(tri == d)) return 0;
                for (int i = 0; i < 3; ++i)
                {
                    int v = tri[i];
                    if (v == a || v == b || v == opposite) continue;
                    foreach (int other in VertexContainingTriangles.GetValuesForKey(a))
                        if (math.any(Triangles[other] == v)) return 0;
                }
            }
            return direction;
        }

        bool IsValidMerge(VertexMerge merge)
        {
            if (!SeamVertexPartners.IsCreated) return IsValidSingleMerge(merge);
            int a = merge.VertexAIndex, b = merge.VertexBIndex;
            if (!IsSeamVertex(a) && !IsSeamVertex(b))
                return IsValidSingleMerge(merge) && PreservesOtherSeamVertices(a, b);
            if (!HasValidVersion(merge) || IsDiscardedVertex(a) || IsDiscardedVertex(b))
                return false;

            int c = SeamVertexPartners[a], d = SeamVertexPartners[b];
            if (c < 0 || d < 0 || c == b || d == a || IsDiscardedVertex(c) || IsDiscardedVertex(d))
                return false;
            var factory = MergeFactory;
            if (factory.IsVertexPreserved(a) || factory.IsVertexPreserved(b) ||
                factory.IsVertexPreserved(c) || factory.IsVertexPreserved(d))
                return false;
            int direction = BoundaryDirection(a, b, c, d);
            if (direction == 0 || BoundaryDirection(c, d, a, b) != -direction ||
                !EqualDeformation(a, c) || !EqualDeformation(b, d) ||
                !PreservesOtherSeamVertices(a, b) || !PreservesOtherSeamVertices(c, d))
                return false;

            if (merge.IsSynchronizedSeamCollapse)
                return merge.PartnerVertexAVersion == VertexVersions[c] && merge.PartnerVertexBVersion == VertexVersions[d] &&
                    IsValidSingleMerge(merge) && IsValidSingleMerge(GetPartnerMerge(merge));

            // Reinsert with the combined geometric QEM cost. Retain the destination's
            // attributes on each chart, so both skinning and morph positions stay matched.
            var q = VertexErrorQuadrics[a] + VertexErrorQuadrics[b] + VertexErrorQuadrics[c] + VertexErrorQuadrics[d];
            var posA = VertexPositionBuffer[a];
            var posB = VertexPositionBuffer[b];
            float costA = q.ComputeError(posA), costB = q.ComputeError(posB);
            merge.IsSynchronizedSeamCollapse = true;
            if (costA > costB)
            {
                (a,b) = (b,a);
                (c,d) = (d,c);
                merge.Position = posB;
                merge.Cost = math.max(0, costB);
            }
            else
            {
                merge.Position = posA;
                merge.Cost = math.max(0, costA);
            }
            if (!math.isfinite(costA) || !math.isfinite(costB)) return false;
            merge.VertexAIndex = a;
            merge.VertexBIndex = b;
            merge.VertexAVersion = VertexVersions[a];
            merge.VertexBVersion = VertexVersions[b];
            merge.PartnerVertexAVersion = VertexVersions[c];
            merge.PartnerVertexBVersion = VertexVersions[d];
            VertexMerges.Enqueue(merge);
            return false;
        }

        readonly VertexMerge GetPartnerMerge(VertexMerge merge)
        {
            merge.VertexAIndex = SeamVertexPartners[merge.VertexAIndex];
            merge.VertexBIndex = SeamVertexPartners[merge.VertexBIndex];
            merge.VertexAVersion = merge.PartnerVertexAVersion;
            merge.VertexBVersion = merge.PartnerVertexBVersion;
            return merge;
        }

        void ApplyCandidate(VertexMerge merge)
        {
            if (merge.IsSynchronizedSeamCollapse)
            {
                var other = GetPartnerMerge(merge);
                ApplyMerge(merge);
                ApplyMerge(other);
            }
            else
                ApplyMerge(merge);
        }

        readonly bool IsValidSingleMerge(VertexMerge merge)
        {
            var vertexA = merge.VertexAIndex;
            var vertexB = merge.VertexBIndex;
            bool versionCheck = HasValidVersion(merge) && !IsDiscardedVertex(vertexA) && !IsDiscardedVertex(vertexB);
            if (!versionCheck)
            {
                return false;
            }
            if (WillMakeContainingTriangleFlipped(merge, vertexA, vertexB))
            {
                return false;
            }
            if (WillMakeContainingTriangleFlipped(merge, vertexB, vertexA))
            {
                return false;
            }
            return true;
        }

        private readonly bool HasValidVersion(VertexMerge merge)
        {
            return merge.VertexAVersion == VertexVersions[merge.VertexAIndex] & merge.VertexBVersion == VertexVersions[merge.VertexBIndex];
        }

        readonly bool WillMakeContainingTriangleFlipped(VertexMerge merge, int vertex, int opponentVertex)
        {
            foreach (var vertexAContainingTriangleIndex in VertexContainingTriangles.GetValuesForKey(vertex))
            {
                var triangle = Triangles[vertexAContainingTriangleIndex];

                if (math.any(triangle == opponentVertex))
                {
                    continue;
                }
                int vertex1, vertex2;

                if (triangle.x == vertex)
                {
                    vertex1 = triangle.y;
                    vertex2 = triangle.z;
                }
                else if (triangle.y == vertex)
                {
                    vertex1 = triangle.z;
                    vertex2 = triangle.x;
                }
                else
                {
                    vertex1 = triangle.x;
                    vertex2 = triangle.y;
                }
                var originalTriangleNormal = TriangleNormals[vertexAContainingTriangleIndex];
                // No reference orientation exists for a face with an invalid original plane.
                if (!math.any(originalTriangleNormal != float3.zero)) continue;

                var triangleVertexPositions = new float3x3
                {
                    c0 = merge.Position,
                    c1 = VertexPositionBuffer[vertex1],
                    c2 = VertexPositionBuffer[vertex2],
                };


                var triangleNormalAfterMerge = math.cross(triangleVertexPositions.c1 - triangleVertexPositions.c0, triangleVertexPositions.c2 - triangleVertexPositions.c0);
                triangleNormalAfterMerge = math.normalize(triangleNormalAfterMerge);
                var dot = math.dot(originalTriangleNormal, triangleNormalAfterMerge);

                if (merge.IsSynchronizedSeamCollapse ? !(dot >= Options.MinNormalDot) : dot < Options.MinNormalDot)
                {
                    return true;
                }
            }
            return false;
        }

        readonly bool IsDiscardedVertex(int vertex) => DiscardedVertex.IsSet(vertex);
        
        void DiscardVertex(int vertex)
        {
            if (!IsDiscardedVertex(vertex))
            {
                DiscardedVertex.Set(vertex, true);
                VertexCount--;
                VertexVersions[vertex]++;
            }

        }
        readonly bool IsDiscardedTriangle(int triangleIndex) => DiscardedTriangle.IsSet(triangleIndex);
        void DiscardTriangle(int triangleIndex)
        {
            if (!IsDiscardedTriangle(triangleIndex))
            {
                DiscardedTriangle.Set(triangleIndex, true);
                TriangleCount--;
            }

        }
        public void ApplyMerge(VertexMerge merge)
        {
            using (ProfilerMarkers.ApplyMerge.Auto())
            {

                var vertexA = merge.VertexAIndex;
                var vertexB = merge.VertexBIndex;
                int2 vertexPair = new(math.min(vertexA, vertexB), math.max(vertexA, vertexB));

                var isSmartLink = SmartLinks.Contains(vertexPair);

                var vertexAIsBorderEdge = VertexIsBorderEdgeBits.IsSet(vertexA);
                var vertexBIsBorderEdge = VertexIsBorderEdgeBits.IsSet(vertexB);

                var containsBorderEdge = vertexAIsBorderEdge | vertexBIsBorderEdge;

                var mergeFactory = MergeFactory;
                var shouldPreserveVertexA = mergeFactory.IsVertexPreserved(vertexA);
                var shouldPreserveVertexB = mergeFactory.IsVertexPreserved(vertexB);

                if (shouldPreserveVertexB)
                {
                    (vertexA, vertexB) = (vertexB, vertexA);
                }

                if (!merge.IsSynchronizedSeamCollapse && !(shouldPreserveVertexA | shouldPreserveVertexB))
                {
                    MergeVertexAttributeData(vertexA, vertexB, merge.Position);
                }

                VertexIsBorderEdgeBits.Set(vertexA, containsBorderEdge);
                VertexIsBorderEdgeBits.Set(vertexB, containsBorderEdge);



                VertexErrorQuadrics.ElementAt(vertexA) += VertexErrorQuadrics[vertexB];

                VertexVersions.ElementAt(vertexA)++;

                using var nonReferencedVertices = new UnsafeList<int>(16, Allocator.Temp);

                using var vertexBContainingTriangles = new UnsafeList<int>(16, Allocator.Temp);
                foreach (var triangleIndex in VertexContainingTriangles.GetValuesForKey(vertexB))
                {
                    vertexBContainingTriangles.Add(triangleIndex);
                }

                VertexContainingTriangles.Remove(vertexB);
                nonReferencedVertices.Add(vertexB);

                // Replace reference to vertexB in triangles to vertexA.
                using (ProfilerMarkers.ResolveMergedVertexReferences.Auto())
                {
                    using var discardingTriangles = new UnsafeList<int>(vertexBContainingTriangles.Length, Allocator.Temp);
                    using (ProfilerMarkers.CollectMergedVertexContainingTriangles.Auto())
                    {
                        foreach (var triangleIndex in vertexBContainingTriangles)
                        {
                            ref var triangleVertices = ref GetTriangleVertices(triangleIndex);


                            // Replace vertexB in triangle to vertexA.
                            if (math.any(triangleVertices == vertexA))
                            {
                                // Triangle vertices (a, b, ?) => (a, a, ?)
                                // The triangle has only 2 vertices... discarding it
                                discardingTriangles.Add(triangleIndex);
                            }
                            else
                            {
                                // Triangle vertices (b, ?, ?) => (a, ?, ?)
                                triangleVertices = math.select(triangleVertices, vertexA, triangleVertices == vertexB);
                                VertexContainingTriangles.Add(vertexA, triangleIndex);
                            }
                        }
                    }


                    foreach (var triangleIndex in discardingTriangles)
                    {
                        // Discard vertex which doesn't belong to any triangle.

                        // We need to collect them to discardingTriangles temporary
                        // because the vertex potentially gets new belonging triangle
                        // while iterating.
                        var triangleVertices = GetTriangleVertices(triangleIndex);
                        for (int i = 0; i < 3; i++)
                        {
                            var vertex = triangleVertices[i];
                            if (vertex == vertexB)
                            {
                                continue;
                            }
                            VertexContainingTriangles.Remove(vertex, triangleIndex);
                            if (!VertexContainingTriangles.ContainsKey(vertex))
                            {

                                nonReferencedVertices.Add(vertex);
                            }
                        }
                        DiscardTriangle(triangleIndex);
                    }
                }


                // Replace all reference to vertexB in merge opponents lookup.
                // Also, we need to recompute merges.

                if (!nonReferencedVertices.Contains(vertexA))
                {
                    using (ProfilerMarkers.RecomputeMerges.Auto())
                    {
                        foreach (var vertexAOpponentVertex in VertexMergeOpponentVertices.GetValuesForKey(vertexA))
                        {
                            if (MergeFactory.TryComputeMerge(new(vertexA, vertexAOpponentVertex), out var position, out var cost))
                            {
                                VertexMerges.Enqueue(new VertexMerge
                                {
                                    VertexAIndex = vertexA,
                                    VertexBIndex = vertexAOpponentVertex,
                                    VertexAVersion = VertexVersions[vertexA],
                                    VertexBVersion = VertexVersions[vertexAOpponentVertex],
                                    Position = position,
                                    Cost = cost,
                                });
                            }

                        }

                        // Recompute merge with vertexB since it was merged into vertexA
                        {
                            using var vertexBOpponentVertices = new UnsafeList<int>(16, Allocator.Temp);
                            foreach (var vertexBOpponentVertex in VertexMergeOpponentVertices.GetValuesForKey(vertexB))
                            {
                                vertexBOpponentVertices.Add(vertexBOpponentVertex);
                            }
                            foreach (var vertexBOpponentVertex in vertexBOpponentVertices)
                            {
                                if (vertexBOpponentVertex == vertexA)
                                {
                                    continue;
                                }

                                foreach (var vertexAOpponentVertex in VertexMergeOpponentVertices.GetValuesForKey(vertexA))
                                {
                                    if (vertexBOpponentVertex == vertexAOpponentVertex)
                                    {
                                        goto NextVertexBOpponent;
                                    }
                                }

                                if (MergeFactory.TryComputeMerge(new(vertexA, vertexBOpponentVertex), out var position, out var cost))
                                {
                                    VertexMerges.Enqueue(new VertexMerge
                                    {
                                        VertexAIndex = vertexA,
                                        VertexBIndex = vertexBOpponentVertex,
                                        VertexAVersion = VertexVersions[vertexA],
                                        VertexBVersion = VertexVersions[vertexBOpponentVertex],
                                        Position = position,
                                        Cost = cost,
                                    });
                                    VertexMergeOpponentVertices.Add(vertexA, vertexBOpponentVertex);
                                    VertexMergeOpponentVertices.Add(vertexBOpponentVertex, vertexA);
                                }
                            NextVertexBOpponent:;
                            }
                        }
                    }

                }
                using (ProfilerMarkers.DiscardNonReferencedVertices.Auto())
                {

                    foreach (var nonReferencedVertex in nonReferencedVertices)
                    {
                        if (IsDiscardedVertex(nonReferencedVertex))
                        {
                            continue;
                        }
                        using var opponentVertices = new UnsafeList<int>(16, Allocator.Temp);
                        foreach (var opponentVertex in VertexMergeOpponentVertices.GetValuesForKey(nonReferencedVertex))
                        {
                            opponentVertices.Add(opponentVertex);
                        }
                        VertexMergeOpponentVertices.Remove(nonReferencedVertex);
                        foreach (var opponentVertex in opponentVertices)
                        {

                            VertexMergeOpponentVertices.Remove(opponentVertex, nonReferencedVertex);
                        }
                        DiscardVertex(nonReferencedVertex);
                    }
                }
            }
        }
        readonly ref int3 GetTriangleVertices(int triangleIndex)
        {
            return ref Triangles.ElementAt(triangleIndex);
        }
        void MergeVertexAttributeData(int vertexA, int vertexB, float3 mergePosition)
        {
            using (ProfilerMarkers.MergeVertexAttributeData.Auto())
            {
                if (Options.UseBarycentricCoordinateInterpolation)
                {

                    foreach (var vertexAContainingTriangleIndex in VertexContainingTriangles.GetValuesForKey(vertexA))
                    {
                        var triangle = Triangles[vertexAContainingTriangleIndex];
                        if (math.any(triangle == vertexB))
                        {
                            float3x3 triangleVertexPositions = new()
                            {
                                c0 = VertexPositionBuffer[triangle.x],
                                c1 = VertexPositionBuffer[triangle.y],
                                c2 = VertexPositionBuffer[triangle.z],
                            };


                            float lerpFactor = ComputeLerpFactor(vertexA, vertexB, mergePosition);
                            var barycentricCoordinate = ComputeBarycentricCoordinate(triangleVertexPositions, mergePosition);


                            VertexPositionBuffer[vertexA] = mergePosition;
                            MergeNormalVertexAttribute(VertexNormalBuffer, triangle, vertexA, barycentricCoordinate);
                            MergeNormalVertexAttribute(VertexTangentBuffer, triangle, vertexA, barycentricCoordinate);

                            MergeVectorVertexAttribute(VertexColorBuffer, triangle, vertexA, barycentricCoordinate);
                            MergeVectorVertexAttribute(VertexTexCoord0Buffer, triangle, vertexA, barycentricCoordinate);
                            MergeVectorVertexAttribute(VertexTexCoord1Buffer, triangle, vertexA, barycentricCoordinate);
                            MergeVectorVertexAttribute(VertexTexCoord2Buffer, triangle, vertexA, barycentricCoordinate);
                            MergeVectorVertexAttribute(VertexTexCoord3Buffer, triangle, vertexA, barycentricCoordinate);
                            MergeVectorVertexAttribute(VertexTexCoord4Buffer, triangle, vertexA, barycentricCoordinate);
                            MergeVectorVertexAttribute(VertexTexCoord5Buffer, triangle, vertexA, barycentricCoordinate);
                            MergeVectorVertexAttribute(VertexTexCoord6Buffer, triangle, vertexA, barycentricCoordinate);
                            MergeVectorVertexAttribute(VertexTexCoord7Buffer, triangle, vertexA, barycentricCoordinate);


                            MergeBlendWeightAndIndices(vertexA, vertexB, lerpFactor);

                            MergeBlendShapes(triangle, vertexA, barycentricCoordinate);
                            return;
                        }
                    }
                }
                else
                {
                    float lerpFactor = ComputeLerpFactor(vertexA, vertexB, mergePosition);

                    VertexPositionBuffer[vertexA] = mergePosition;

                    MergeNormalVertexAttribute(VertexNormalBuffer, vertexA, vertexB, lerpFactor);
                    MergeNormalVertexAttribute(VertexTangentBuffer, vertexA, vertexB, lerpFactor);

                    MergeVectorVertexAttribute(VertexColorBuffer, vertexA, vertexB, lerpFactor);
                    MergeVectorVertexAttribute(VertexTexCoord0Buffer, vertexA, vertexB, lerpFactor);
                    MergeVectorVertexAttribute(VertexTexCoord1Buffer, vertexA, vertexB, lerpFactor);
                    MergeVectorVertexAttribute(VertexTexCoord2Buffer, vertexA, vertexB, lerpFactor);
                    MergeVectorVertexAttribute(VertexTexCoord3Buffer, vertexA, vertexB, lerpFactor);
                    MergeVectorVertexAttribute(VertexTexCoord4Buffer, vertexA, vertexB, lerpFactor);
                    MergeVectorVertexAttribute(VertexTexCoord5Buffer, vertexA, vertexB, lerpFactor);
                    MergeVectorVertexAttribute(VertexTexCoord6Buffer, vertexA, vertexB, lerpFactor);
                    MergeVectorVertexAttribute(VertexTexCoord7Buffer, vertexA, vertexB, lerpFactor);

                    MergeBlendWeightAndIndices(vertexA, vertexB, lerpFactor);

                    MergeBlendShapes(vertexA, vertexB, lerpFactor);
                }
            }



        }
        readonly float ComputeLerpFactor(int vertexA, int vertexB, float3 mergePosition)
        {
            var a = VertexPositionBuffer[vertexA];
            var b = VertexPositionBuffer[vertexB];
            var c = mergePosition;
            var ab = b - a;
            var ac = c - a;
            return math.saturate(math.dot(ab, ac) / math.lengthsq(ab));
        }

        readonly float3 ComputeBarycentricCoordinate(float3x3 triangleVertexPositions, float3 position)
        {
            var AB = triangleVertexPositions.c1 - triangleVertexPositions.c0;
            var AC = triangleVertexPositions.c2 - triangleVertexPositions.c0;
            var AP = position - triangleVertexPositions.c0;

            var dotABAB = math.dot(AB, AB);
            var dotABAC = math.dot(AB, AC);
            var dotACAC = math.dot(AC, AC);
            var dotAPAB = math.dot(AP, AB);
            var dotAPAC = math.dot(AP, AC);
            var denom = dotABAB * dotACAC - dotABAC * dotABAC;

            // Make sure the denominator is not too small to cause math problems
            const float DenomEpilson = 0.00000001f;
            if (math.abs(denom) < DenomEpilson)
            {
                denom = DenomEpilson;
            }

            var y = (dotACAC * dotAPAB - dotABAC * dotAPAC) / denom;
            var z = (dotABAB * dotAPAC - dotABAC * dotAPAB) / denom;
            var x = 1 - y - z;
            return new(x, y, z);
        }

        static void MergeVectorVertexAttribute(Span<float4> vertexAttributeData, int vertexA, int vertexB, float lerpFactor)
        {
            if (!vertexAttributeData.IsEmpty)
            {
                vertexAttributeData[vertexA] = math.lerp(vertexAttributeData[vertexA], vertexAttributeData[vertexB], lerpFactor);
            }
        }
        static void MergeVectorVertexAttribute(Span<float4> vertexAttributeData, int3 triangle, int destinationVertex, float3 barycentricCoordinate)
        {
            if (!vertexAttributeData.IsEmpty)
            {
                vertexAttributeData[destinationVertex] = vertexAttributeData[triangle.x] * barycentricCoordinate.x + vertexAttributeData[triangle.y] * barycentricCoordinate.y + vertexAttributeData[triangle.z] * barycentricCoordinate.z;
            }
        }
        static void MergeNormalVertexAttribute(Span<float4> vertexAttributeData, int vertexA, int vertexB, float lerpFactor)
        {
            if (!vertexAttributeData.IsEmpty)
            {
                vertexAttributeData[vertexA].xyz = math.normalizesafe(math.lerp(vertexAttributeData[vertexA].xyz, vertexAttributeData[vertexB].xyz, lerpFactor));
            }
        }
        static void MergeNormalVertexAttribute(Span<float4> vertexAttributeData, int3 triangle, int destinationVertex, float3 barycentricCoordinate)
        {
            if (!vertexAttributeData.IsEmpty)
            {
                vertexAttributeData[destinationVertex].xyz = math.normalizesafe(vertexAttributeData[triangle.x].xyz * barycentricCoordinate.x + vertexAttributeData[triangle.y].xyz * barycentricCoordinate.y + vertexAttributeData[triangle.z].xyz * barycentricCoordinate.z);
            }
        }

        void MergeBlendShapes(int vertexA, int vertexB, float lerpFactor)
        {
            for (int shapeIndex = 0; shapeIndex < BlendShapes.Length; shapeIndex++)
            {
                var frames = BlendShapes[shapeIndex].Frames;
                for (int frameIndex = 0; frameIndex < frames.Length; frameIndex++)
                {
                    var frame = frames[frameIndex];
                    var deltaVertices = frame.DeltaVertices;
                    var deltaNormals = frame.DeltaNormals;
                    var deltaTangents = frame.DeltaTangents;
                    deltaVertices[vertexA] = math.lerp(deltaVertices[vertexA], deltaVertices[vertexB], lerpFactor);


                    deltaNormals[vertexA] = math.normalizesafe(math.lerp(deltaNormals[vertexA], deltaNormals[vertexB], lerpFactor));

                    deltaTangents[vertexA] = math.normalizesafe(math.lerp(deltaTangents[vertexA], deltaTangents[vertexB], lerpFactor));
                }
            }
        }


        void MergeBlendShapes(int3 triangle, int destinationVertex, float3 barycentricCoordinate)
        {
            for (int shapeIndex = 0; shapeIndex < BlendShapes.Length; shapeIndex++)
            {
                var frames = BlendShapes[shapeIndex].Frames;
                for (int frameIndex = 0; frameIndex < frames.Length; frameIndex++)
                {
                    var frame = frames[frameIndex];
                    var deltaVertices = frame.DeltaVertices;
                    var deltaNormals = frame.DeltaNormals;
                    var deltaTangents = frame.DeltaTangents;
                    deltaVertices[destinationVertex] = deltaVertices[triangle.x] * barycentricCoordinate.x + deltaVertices[triangle.y] * barycentricCoordinate.y + deltaVertices[triangle.z] * barycentricCoordinate.z;
                    deltaNormals[destinationVertex] = math.normalizesafe(deltaNormals[triangle.x] * barycentricCoordinate.x + deltaNormals[triangle.y] * barycentricCoordinate.y + deltaNormals[triangle.z] * barycentricCoordinate.z);
                    deltaTangents[destinationVertex] = math.normalizesafe(deltaTangents[triangle.x] * barycentricCoordinate.x + deltaTangents[triangle.y] * barycentricCoordinate.y + deltaTangents[triangle.z] * barycentricCoordinate.z);


                }
            }
        }

        [SkipLocalsInit]
        internal void MergeBlendWeightAndIndices(int vertexA, int vertexB, float lerpFactor)
        {
            if (VertexBlendWeightBuffer.Length != 0 && VertexBlendIndicesBuffer.Length != 0)
            {
                var vertexBlendWeights = VertexBlendWeightBuffer.AsSpan();
                var vertexBlendIndices = VertexBlendIndicesBuffer.AsSpan();

                var dimension = VertexBlendIndicesBuffer.Length / VertexPositionBuffer.Length;

                Span<float> blendWeightsAB = stackalloc float[dimension * 2];
                Span<uint> blendIndicesAB = stackalloc uint[dimension * 2];

                var blendWeightsA = blendWeightsAB[..dimension];
                vertexBlendWeights.Slice(vertexA * dimension, dimension).CopyTo(blendWeightsA);
                var blendWeightsB = blendWeightsAB.Slice(dimension, dimension);
                vertexBlendWeights.Slice(vertexB * dimension, dimension).CopyTo(blendWeightsB);

                var blendIndicesA = blendIndicesAB[..dimension];
                vertexBlendIndices.Slice(vertexA * dimension, dimension).CopyTo(blendIndicesA);
                var blendIndicesB = blendIndicesAB.Slice(dimension, dimension);
                vertexBlendIndices.Slice(vertexB * dimension, dimension).CopyTo(blendIndicesB);

                foreach (ref var weightA in blendWeightsA)
                {
                    weightA *= 1 - lerpFactor;
                }
                foreach (ref var weightB in blendWeightsB)
                {
                    weightB *= lerpFactor;
                }

                // Treat NaN as an empty influence before matching or ranking weights.
                foreach (ref var weight in blendWeightsAB)
                {
                    if (math.isnan(weight))
                        weight = 0f;
                }

                // Preprocessing makes positive influences unique per vertex.
                // Ignore padding and already consumed influences when matching IDs.
                for (int a = 0; a < blendIndicesA.Length; a++)
                {
                    ref var weightA = ref blendWeightsA[a];
                    if (!(weightA > 0f))
                        continue;

                    var indexA = blendIndicesA[a];

                    for (int b = 0; b < blendIndicesB.Length; b++)
                    {
                        if (indexA != blendIndicesB[b])
                            continue;

                        ref var weightB = ref blendWeightsB[b];
                        if (!(weightB > 0f))
                            continue;

                        weightA += weightB;
                        weightB = float.NegativeInfinity;
                        break;
                    }
                }

                var mergedBlendWeights = vertexBlendWeights.Slice(vertexA * dimension, dimension);
                var mergedBlendIndices = vertexBlendIndices.Slice(vertexA * dimension, dimension);

                for (int mergedBlendWeightIndex = 0; mergedBlendWeightIndex < dimension; mergedBlendWeightIndex++)
                {
                    var maxBlendWeightIndex = 0;
                    var maxBlendWeight = blendWeightsAB[maxBlendWeightIndex];
                    for (int i = 1; i < blendWeightsAB.Length; i++)
                    {
                        var blendWeight = blendWeightsAB[i];

                        if (blendWeight > maxBlendWeight)
                        {
                            maxBlendWeight = blendWeight;
                            maxBlendWeightIndex = i;
                        }
                    }
                    mergedBlendWeights[mergedBlendWeightIndex] = maxBlendWeight;
                    mergedBlendIndices[mergedBlendWeightIndex] = blendIndicesAB[maxBlendWeightIndex];

                    blendWeightsAB[maxBlendWeightIndex] = float.NegativeInfinity;
                }

                var mergedBlendWeightSum = 0f;
                foreach (var weight in mergedBlendWeights)
                {
                    mergedBlendWeightSum += weight;
                }

                if (mergedBlendWeightSum > 0f)
                {
                    foreach (ref var weight in mergedBlendWeights)
                    {
                        weight /= mergedBlendWeightSum;
                    }
                }
            }
        }
    }
}
