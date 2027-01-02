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
    partial struct SimplifyJob : IJob
    {
        [BurstCompile]
        internal static class ProfilerMarkers
        {
            public static readonly ProfilerMarker MergeVertexAttributeData = new(nameof(MergeVertexAttributeData));
            public static readonly ProfilerMarker ResolveMergedVertexReferences = new(nameof(ResolveMergedVertexReferences));
            public static readonly ProfilerMarker CollectMergedVertexContainingTriangles = new(nameof(CollectMergedVertexContainingTriangles));
            public static readonly ProfilerMarker RecomputeMerges = new(nameof(RecomputeMerges));
            public static readonly ProfilerMarker ApplySingleMerge = new(nameof(ApplySingleMerge));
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

        public NativeList<BlendShapeData> BlendShapes;

        public NativeArray<int3> Triangles;
        public NativeArray<int> VertexVersions;
        public NativeArray<ErrorQuadric> VertexErrorQuadrics;
        public NativeArray<AppearanceQuadric> AppearanceQuadrics;
        public int AppearanceComponentCount;
        public FixedList64Bytes<int> AppearanceDimensions;
        public NativeParallelMultiHashMap<int, int> VertexContainingTriangles;
        public NativeParallelMultiHashMap<int, int> VertexMergeOpponentVertices;
        public NativeBitArray VertexIsBorderEdgeBits;
        public NativeMinPriorityQueue<VertexMerge> VertexMerges;
        public MeshSimplifierOptions Options;

        public NativeBitArray DiscardedVertex;

        public NativeBitArray DiscardedTriangle;
        public NativeBitArray PreserveBorderEdgesBoneIndices;

        public NativeArray<float3> TriangleNormals;
        [ReadOnly]

        public Mesh.MeshData Mesh;

        public MeshSimplificationTarget SimplificationTarget;
        private int VertexCount;
        private int TriangleCount;
        readonly MergeFactory MergeFactory => new()
        {
            VertexPositionBuffer = VertexPositionBuffer,
            VertexBlendIndicesBuffer = VertexBlendIndicesBuffer,
            VertexErrorQuadrics = VertexErrorQuadrics,
            AppearanceQuadrics = AppearanceQuadrics,
            AppearanceComponentCount = AppearanceComponentCount,
            VertexIsBorderEdgeBits = VertexIsBorderEdgeBits,
            PreserveBorderEdgesBoneIndices = PreserveBorderEdgesBoneIndices,
            PreserveBorderEdges = Options.PreserveBorderEdges,
            VertexBlendWeightBuffer = VertexBlendWeightBuffer,
            BoneWeightDifferenceCost = Options.BoneWeightDifferenceCost,
        };

        public void Execute()
        {
            VertexCount = DiscardedVertex.Length - DiscardedVertex.CountBits(0, DiscardedVertex.Length);
            TriangleCount = DiscardedTriangle.Length - DiscardedTriangle.CountBits(0, DiscardedTriangle.Length);
            Simplify();
        }

        void Simplify()
        {
            using var topology = new GeometryTopologyScratch(HasGeometryState);
            switch (SimplificationTarget.Kind)
            {
                case MeshSimplificationTargetKind.RelativeVertexCount:
                case MeshSimplificationTargetKind.AbsoluteVertexCount:
                    {
                        var targetVertexCount = SimplificationTarget.Kind == MeshSimplificationTargetKind.RelativeVertexCount
                            ? (int)(Mesh.vertexCount * SimplificationTarget.Value)
                            : (int)SimplificationTarget.Value;
                        while (targetVertexCount < VertexCount && VertexMerges.TryDequeue(out var merge))
                        {
                            if (IsValidMerge(merge, topology))
                            {
                                ApplyMerge(merge);
                            }
                        }
                    }
                    break;

                case MeshSimplificationTargetKind.RelativeTriangleCount:
                case MeshSimplificationTargetKind.AbsoluteTriangleCount:
                    {
                        var targetTriangleCount = SimplificationTarget.Kind == MeshSimplificationTargetKind.RelativeTriangleCount
                            ? (int)(Triangles.Length * SimplificationTarget.Value)
                            : (int)SimplificationTarget.Value;
                        while (targetTriangleCount < TriangleCount && VertexMerges.TryDequeue(out var merge))
                        {
                            if (IsValidMerge(merge, topology))
                            {
                                ApplyMerge(merge);
                            }
                        }
                    }
                    break;

                case MeshSimplificationTargetKind.ScaledTotalError:
                case MeshSimplificationTargetKind.AbsoluteTotalError:
                    {
                        var maxTotalError = SimplificationTarget.Value;
                        if (SimplificationTarget.Kind == MeshSimplificationTargetKind.ScaledTotalError)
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
                            maxTotalError = SimplificationTarget.Value * boundsScale * vertexCountScale;
                        }

                        if (HasGeometryState)
                        {
                            SimplifyGeometryToError(maxTotalError, topology);
                            break;
                        }

                        var totalError = 0f;

                        while (VertexMerges.TryPeek(out var merge) && totalError + merge.Cost < maxTotalError)
                        {
                            VertexMerges.Dequeue();
                            if (IsValidMerge(merge, topology))
                            {
                                ApplyMerge(merge);
                                totalError += merge.Cost;
                            }
                        }
                    }
                    break;
            }
        }

        void SimplifyGeometryToError(float maxTotalError, in GeometryTopologyScratch topology)
        {
            float totalError = 0f;
            using var deferred = new UnsafeList<VertexMerge>(16, Allocator.Temp);
            while (totalError < maxTotalError && VertexMerges.TryDequeue(out var merge))
            {
                if (!IsValidGeometryMerge(merge, topology))
                {
                    continue;
                }
                // Queue order uses error per vertex, not total error.
                // Require a cost below the budget; NaN must not pass.
                if (!(totalError + merge.Cost < maxTotalError))
                {
                    deferred.Add(merge);
                    continue;
                }
                ApplyGeometryMerge(merge);
                totalError += merge.Cost;
            }
            for (int i = 0; i < deferred.Length; i++)
            {
                var merge = deferred[i];
                if (HasValidGeometryVersion(merge))
                {
                    VertexMerges.Enqueue(merge);
                }
            }
        }

        void ApplyMerge(VertexMerge merge)
        {
            if (HasGeometryState)
            {
                ApplyGeometryMerge(merge);
            }
            else
            {
                ApplySingleMerge(merge);
            }
        }

        readonly bool IsValidMerge(VertexMerge merge, in GeometryTopologyScratch topology)
        {
            return HasGeometryState ? IsValidGeometryMerge(merge, topology) : IsValidSingleMerge(merge);
        }

        readonly bool IsValidSingleMerge(VertexMerge merge)
        {
            var vertexA = merge.VertexA.Index;
            var vertexB = merge.VertexB.Index;
            bool versionCheck = HasValidAttributeVersion(merge);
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

        /// <summary>Checks both endpoint versions in the attribute vertex space.</summary>
        private readonly bool HasValidAttributeVersion(VertexMerge merge)
        {
            return merge.IsCurrent(VertexVersions[merge.VertexA.Index], VertexVersions[merge.VertexB.Index]);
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
                if (!IsTriangleNormalValid(vertexAContainingTriangleIndex, merge.Position,
                    VertexPositionBuffer[vertex1], VertexPositionBuffer[vertex2]))
                {
                    return true;
                }
            }
            return false;
        }

        readonly bool IsTriangleNormalValid(int triangleIndex, float3 position, float3 nextPosition, float3 lastPosition)
        {
            var originalNormal = TriangleNormals[triangleIndex];
            // No reference orientation exists for a face with an invalid original plane.
            if (math.all(originalNormal == float3.zero))
            {
                return true;
            }

            var normal = math.normalize(math.cross(nextPosition - position, lastPosition - position));
            return math.dot(originalNormal, normal) >= Options.MinNormalDot;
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
        void ApplySingleMerge(VertexMerge merge)
        {
            using (ProfilerMarkers.ApplySingleMerge.Auto())
            {

                var vertexA = merge.VertexA.Index;
                var vertexB = merge.VertexB.Index;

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

                if (!shouldPreserveVertexA && !shouldPreserveVertexB)
                {
                    MergeVertexAttributeData(vertexA, vertexB, merge.Position);
                }

                MergeAppearance(vertexA, vertexB);
                if (!shouldPreserveVertexA && !shouldPreserveVertexB)
                {
                    WriteAppearance(vertexA, merge.Position);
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
                            RefreshMergeCandidate(new int2(vertexA, vertexAOpponentVertex));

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

                                if (RefreshMergeCandidate(new int2(vertexA, vertexBOpponentVertex)))
                                {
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
        bool RefreshMergeCandidate(int2 edge)
        {
            var factory = MergeFactory;
            if (!factory.TryComputeMerge(edge, out var merge))
            {
                return false;
            }

            EnqueueCandidate(merge);
            return true;
        }

        void EnqueueCandidate(VertexMerge merge)
        {
            merge.VertexA = new VersionedVertex(merge.VertexA.Index, VertexVersions[merge.VertexA.Index]);
            merge.VertexB = new VersionedVertex(merge.VertexB.Index, VertexVersions[merge.VertexB.Index]);
            VertexMerges.Enqueue(merge);
        }

        readonly ref int3 GetTriangleVertices(int triangleIndex)
        {
            return ref Triangles.ElementAt(triangleIndex);
        }
        void MergeAppearance(int surviving, int absorbed)
        {
            for (int component = 0; component < AppearanceComponentCount; component++)
            {
                int index = surviving * AppearanceComponentCount + component;
                AppearanceQuadrics[index] += AppearanceQuadrics[absorbed * AppearanceComponentCount + component];
            }
        }

        void WriteAppearance(int wedge, float3 position)
        {
            if (AppearanceComponentCount == 0)
            {
                return;
            }

            int offset = wedge * AppearanceComponentCount;
            for (int channel = 0; channel < AppearanceDimensions.Length; channel++)
            {
                int dimension = AppearanceDimensions[channel];
                if (dimension == 0)
                {
                    continue;
                }

                var buffer = GetAppearanceBuffer(channel);
                var value = buffer[wedge];
                for (int component = 0; component < dimension; component++, offset++)
                {
                    var quadric = AppearanceQuadrics[offset];
                    float prediction = quadric.Predict(position);
                    if (quadric.Weight > 0f && math.isfinite(prediction))
                    {
                        value[component] = prediction;
                    }
                }
                buffer[wedge] = value;
            }
        }

        readonly NativeArray<float4> GetAppearanceBuffer(int channel) => channel switch
        {
            0 => VertexColorBuffer,
            1 => VertexTexCoord0Buffer,
            2 => VertexTexCoord1Buffer,
            3 => VertexTexCoord2Buffer,
            4 => VertexTexCoord3Buffer,
            5 => VertexTexCoord4Buffer,
            6 => VertexTexCoord5Buffer,
            7 => VertexTexCoord6Buffer,
            _ => VertexTexCoord7Buffer,
        };

        void MergeVertexAttributeData(int vertexA, int vertexB, float3 mergePosition, bool geometryOwnsDeformation = false)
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


                            if (!geometryOwnsDeformation)
                            {
                                VertexPositionBuffer[vertexA] = mergePosition;
                            }

                            MergeTriangleAttributes(triangle, vertexA, barycentricCoordinate);
                            if (!geometryOwnsDeformation)
                            {
                                MergeBlendWeightAndIndices(vertexA, vertexB, lerpFactor);
                            }

                            return;
                        }
                    }
                }
                if (!Options.UseBarycentricCoordinateInterpolation || geometryOwnsDeformation)
                {
                    float lerpFactor = ComputeLerpFactor(vertexA, vertexB, mergePosition);

                    if (!geometryOwnsDeformation)
                    {
                        VertexPositionBuffer[vertexA] = mergePosition;
                    }

                    MergeEdgeVectorAttributes(vertexA, vertexB, lerpFactor);
                    if (!geometryOwnsDeformation)
                    {
                        MergeBlendWeightAndIndices(vertexA, vertexB, lerpFactor);
                    }

                    MergeBlendShapes(vertexA, vertexB, lerpFactor);
                }
            }



        }
        void MergeEdgeVectorAttributes(int vertexA, int vertexB, float lerpFactor)
        {
            MergeDirectionVertexAttribute(VertexNormalBuffer, vertexA, vertexB, lerpFactor);
            MergeDirectionVertexAttribute(VertexTangentBuffer, vertexA, vertexB, lerpFactor);

            MergeVectorVertexAttribute(VertexColorBuffer, vertexA, vertexB, lerpFactor);
            MergeVectorVertexAttribute(VertexTexCoord0Buffer, vertexA, vertexB, lerpFactor);
            MergeVectorVertexAttribute(VertexTexCoord1Buffer, vertexA, vertexB, lerpFactor);
            MergeVectorVertexAttribute(VertexTexCoord2Buffer, vertexA, vertexB, lerpFactor);
            MergeVectorVertexAttribute(VertexTexCoord3Buffer, vertexA, vertexB, lerpFactor);
            MergeVectorVertexAttribute(VertexTexCoord4Buffer, vertexA, vertexB, lerpFactor);
            MergeVectorVertexAttribute(VertexTexCoord5Buffer, vertexA, vertexB, lerpFactor);
            MergeVectorVertexAttribute(VertexTexCoord6Buffer, vertexA, vertexB, lerpFactor);
            MergeVectorVertexAttribute(VertexTexCoord7Buffer, vertexA, vertexB, lerpFactor);
        }

        void MergeTriangleAttributes(int3 triangle, int vertexA, float3 barycentricCoordinate)
        {
            MergeDirectionVertexAttribute(VertexNormalBuffer, triangle, vertexA, barycentricCoordinate);
            MergeDirectionVertexAttribute(VertexTangentBuffer, triangle, vertexA, barycentricCoordinate);

            MergeVectorVertexAttribute(VertexColorBuffer, triangle, vertexA, barycentricCoordinate);
            MergeVectorVertexAttribute(VertexTexCoord0Buffer, triangle, vertexA, barycentricCoordinate);
            MergeVectorVertexAttribute(VertexTexCoord1Buffer, triangle, vertexA, barycentricCoordinate);
            MergeVectorVertexAttribute(VertexTexCoord2Buffer, triangle, vertexA, barycentricCoordinate);
            MergeVectorVertexAttribute(VertexTexCoord3Buffer, triangle, vertexA, barycentricCoordinate);
            MergeVectorVertexAttribute(VertexTexCoord4Buffer, triangle, vertexA, barycentricCoordinate);
            MergeVectorVertexAttribute(VertexTexCoord5Buffer, triangle, vertexA, barycentricCoordinate);
            MergeVectorVertexAttribute(VertexTexCoord6Buffer, triangle, vertexA, barycentricCoordinate);
            MergeVectorVertexAttribute(VertexTexCoord7Buffer, triangle, vertexA, barycentricCoordinate);
            MergeBlendShapes(triangle, vertexA, barycentricCoordinate);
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
            var ab = triangleVertexPositions.c1 - triangleVertexPositions.c0;
            var ac = triangleVertexPositions.c2 - triangleVertexPositions.c0;
            var ap = position - triangleVertexPositions.c0;

            var dotABAB = math.dot(ab, ab);
            var dotABAC = math.dot(ab, ac);
            var dotACAC = math.dot(ac, ac);
            var dotAPAB = math.dot(ap, ab);
            var dotAPAC = math.dot(ap, ac);
            var denom = dotABAB * dotACAC - dotABAC * dotABAC;

            // Make sure the denominator is not too small to cause math problems
            const float denomEpsilon = 0.00000001f;
            if (math.abs(denom) < denomEpsilon)
            {
                denom = denomEpsilon;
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
        static void MergeDirectionVertexAttribute(Span<float4> vertexAttributeData, int vertexA, int vertexB, float lerpFactor)
        {
            if (!vertexAttributeData.IsEmpty)
            {
                vertexAttributeData[vertexA].xyz = math.lerp(vertexAttributeData[vertexA].xyz, vertexAttributeData[vertexB].xyz, lerpFactor);
            }
        }
        static void MergeDirectionVertexAttribute(Span<float4> vertexAttributeData, int3 triangle, int destinationVertex, float3 barycentricCoordinate)
        {
            if (!vertexAttributeData.IsEmpty)
            {
                vertexAttributeData[destinationVertex].xyz = vertexAttributeData[triangle.x].xyz * barycentricCoordinate.x + vertexAttributeData[triangle.y].xyz * barycentricCoordinate.y + vertexAttributeData[triangle.z].xyz * barycentricCoordinate.z;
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


                    deltaNormals[vertexA] = math.lerp(deltaNormals[vertexA], deltaNormals[vertexB], lerpFactor);

                    deltaTangents[vertexA] = math.lerp(deltaTangents[vertexA], deltaTangents[vertexB], lerpFactor);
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
                    deltaNormals[destinationVertex] = deltaNormals[triangle.x] * barycentricCoordinate.x + deltaNormals[triangle.y] * barycentricCoordinate.y + deltaNormals[triangle.z] * barycentricCoordinate.z;
                    deltaTangents[destinationVertex] = deltaTangents[triangle.x] * barycentricCoordinate.x + deltaTangents[triangle.y] * barycentricCoordinate.y + deltaTangents[triangle.z] * barycentricCoordinate.z;


                }
            }
        }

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
                    {
                        weight = 0f;
                    }
                }

                // Preprocessing makes positive influences unique per vertex.
                // Ignore padding and already consumed influences when matching IDs.
                for (int a = 0; a < blendIndicesA.Length; a++)
                {
                    ref var weightA = ref blendWeightsA[a];
                    // Only positive weights contribute; NaN is not a valid influence.
                    if (!(weightA > 0f))
                    {
                        continue;
                    }

                    var indexA = blendIndicesA[a];

                    for (int b = 0; b < blendIndicesB.Length; b++)
                    {
                        if (indexA != blendIndicesB[b])
                        {
                            continue;
                        }

                        ref var weightB = ref blendWeightsB[b];
                        // Ignore NaN here as well as non-positive weights.
                        if (!(weightB > 0f))
                        {
                            continue;
                        }

                        weightA += weightB;
                        weightB = float.NegativeInfinity;
                        break;
                    }
                }

                var mergedBlendWeights = vertexBlendWeights.Slice(vertexA * dimension, dimension);
                var mergedBlendIndices = vertexBlendIndices.Slice(vertexA * dimension, dimension);

                var mergedBlendWeightSum = 0f;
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
                    mergedBlendWeightSum += maxBlendWeight;

                    blendWeightsAB[maxBlendWeightIndex] = float.NegativeInfinity;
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
