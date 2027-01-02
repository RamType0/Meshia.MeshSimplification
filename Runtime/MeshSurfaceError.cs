using System;
using System.Collections.Generic;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;
using static Unity.Mathematics.math;

namespace Meshia.MeshSimplification
{
    /// <summary>Estimates geometric distances between triangle mesh surfaces.</summary>
    public struct MeshSurfaceError : INativeDisposable
    {
        private NativeList<Vector3> vertices;
        private NativeList<Triangle> sourceTriangles;
        private NativeList<Triangle> destinationTriangles;
        private NativeList<Node> nodes;

        /// <summary>Allocates reusable working memory for the measurement jobs.</summary>
        public MeshSurfaceError(AllocatorManager.AllocatorHandle allocator)
        {
            vertices = new(allocator);
            sourceTriangles = new(allocator);
            destinationTriangles = new(allocator);
            nodes = new(allocator);
        }

        /// <summary>Schedules a comparison of two surfaces in a shared mesh-local coordinate system.</summary>
        /// <remarks>
        /// Keep both mesh data snapshots and the result alive until the returned handle completes.
        /// This instance owns its scratch buffers; do not dispose copies or schedule overlapping
        /// work on the same instance without chaining the previous handle as a dependency.
        /// If either mesh has no nondegenerate triangles or contains invalid triangle geometry,
        /// the job writes a result with <see cref="Measurement.IsValid"/> set to false.
        /// The job does not take ownership of the snapshots or the result.
        /// </remarks>
        public JobHandle ScheduleMeasure(Mesh.MeshData source, Mesh.MeshData destination,
            NativeReference<Measurement> result, JobHandle dependency = default)
        {
            return new MeasureJob
            {
                Source = source,
                Destination = destination,
                Result = result,
                Vertices = vertices,
                SourceTriangles = sourceTriangles,
                DestinationTriangles = destinationTriangles,
                Nodes = nodes,
            }.Schedule(dependency);
        }

        /// <summary>Releases the working memory after all measurement jobs using this instance.</summary>
        public JobHandle Dispose(JobHandle inputDeps)
        {
            return JobHandle.CombineDependencies(
                JobHandle.CombineDependencies(vertices.Dispose(inputDeps), sourceTriangles.Dispose(inputDeps)),
                JobHandle.CombineDependencies(destinationTriangles.Dispose(inputDeps), nodes.Dispose(inputDeps)));
        }

        /// <summary>Releases the working memory. Complete all jobs using it first.</summary>
        public void Dispose()
        {
            vertices.Dispose();
            sourceTriangles.Dispose();
            destinationTriangles.Dispose();
            nodes.Dispose();
        }

        /// <summary>Bidirectional sampled surface distances in mesh-local units.</summary>
        public readonly struct Measurement
        {
            internal readonly DirectedError Forward;
            internal readonly DirectedError Reverse;

            /// <summary>Whether both surfaces had valid, nondegenerate triangle geometry.</summary>
            public bool IsValid => Forward.Area > 0 && Reverse.Area > 0;
            /// <summary>Square root of the mean of the two area-weighted directional mean squared distances, or NaN if invalid.</summary>
            public double Rms => IsValid ? sqrt((Forward.WeightedSquaredError / Forward.Area + Reverse.WeightedSquaredError / Reverse.Area) / 2) : double.NaN;
            /// <summary>Largest sampled distance in either direction, not an upper bound on the true maximum, or NaN if invalid.</summary>
            public double SampledMax => IsValid ? sqrt(max(Forward.MaxSquaredError, Reverse.MaxSquaredError)) : double.NaN;

            internal Measurement(DirectedError forward, DirectedError reverse)
            {
                Forward = forward;
                Reverse = reverse;
            }
        }

        /// <summary>Compares two mesh surfaces in a shared mesh-local coordinate system.</summary>
        /// <remarks>
        /// Call on the Unity main thread with readable meshes. This method is synchronous and
        /// allocates working memory. It does not modify the inputs or apply transforms, skinning,
        /// or blend shapes. Three interior points per nondegenerate triangle are sampled.
        /// </remarks>
        /// <exception cref="ArgumentNullException">A mesh is null or destroyed.</exception>
        /// <exception cref="ArgumentException">A mesh is unreadable, has no nondegenerate triangles, or has a non-finite vertex referenced by a triangle.</exception>
        public static Measurement Measure(Mesh source, Mesh destination)
        {
            using var evaluator = new MeshSurfaceError(Allocator.TempJob);
            using var result = new NativeReference<Measurement>(Allocator.TempJob);
            return MeasurePair(source, destination, evaluator, result);
        }

        /// <summary>Compares corresponding mesh pairs by index and combines their surface errors.</summary>
        /// <remarks>
        /// Each pair must share its own mesh-local coordinate system and use the same units as
        /// the other pairs. Distances are only measured within a pair. Triangle area is pooled
        /// across pairs separately for each direction. See <see cref="Measure(Mesh, Mesh)"/> for
        /// mesh requirements and sampling details.
        /// </remarks>
        /// <exception cref="ArgumentNullException">A list is null or a mesh is null or destroyed.</exception>
        /// <exception cref="ArgumentException">The lists are empty or differ in length, or a mesh is invalid.</exception>
        public static Measurement MeasureBatch(IReadOnlyList<Mesh> sources, IReadOnlyList<Mesh> destinations)
        {
            if (sources == null)
            {
                throw new ArgumentNullException(nameof(sources));
            }
            if (destinations == null)
            {
                throw new ArgumentNullException(nameof(destinations));
            }
            if (sources.Count == 0)
            {
                throw new ArgumentException("At least one mesh pair is required.", nameof(sources));
            }
            if (sources.Count != destinations.Count)
            {
                throw new ArgumentException("The mesh lists must have the same length.", nameof(destinations));
            }

            using var evaluator = new MeshSurfaceError(Allocator.TempJob);
            using var result = new NativeReference<Measurement>(Allocator.TempJob);
            var forward = new DirectedError();
            var reverse = new DirectedError();
            for (int i = 0; i < sources.Count; i++)
            {
                var pair = MeasurePair(sources[i], destinations[i], evaluator, result);
                forward.Combine(pair.Forward);
                reverse.Combine(pair.Reverse);
            }
            return new Measurement(forward, reverse);
        }

        /// <inheritdoc cref="MeasureBatch"/>
        public static Measurement Measure(IReadOnlyList<Mesh> sources, IReadOnlyList<Mesh> destinations) =>
            MeasureBatch(sources, destinations);

        private static Measurement MeasurePair(Mesh source, Mesh destination, MeshSurfaceError evaluator, NativeReference<Measurement> result)
        {
            CheckReadable(source, nameof(source));
            CheckReadable(destination, nameof(destination));
            using var sourceData = Mesh.AcquireReadOnlyMeshData(source);
            using var destinationData = Mesh.AcquireReadOnlyMeshData(destination);
            evaluator.ScheduleMeasure(sourceData[0], destinationData[0], result).Complete();
            var measurement = result.Value;
            if (!measurement.IsValid)
            {
                throw new ArgumentException("Both meshes must contain nondegenerate triangles and have valid triangle geometry.");
            }
            return measurement;
        }

        private static void CheckReadable(Mesh mesh, string parameterName)
        {
            if (mesh == null)
            {
                throw new ArgumentNullException(parameterName);
            }
            if (!mesh.isReadable)
            {
                throw new ArgumentException($"{mesh.name}: mesh is not readable", parameterName);
            }
        }

        [BurstCompile]
        private struct MeasureJob : IJob
        {
            [ReadOnly] public Mesh.MeshData Source;
            [ReadOnly] public Mesh.MeshData Destination;
            [WriteOnly] public NativeReference<Measurement> Result;

            public NativeList<Vector3> Vertices;
            public NativeList<Triangle> SourceTriangles;
            public NativeList<Triangle> DestinationTriangles;
            public NativeList<Node> Nodes;

            public void Execute()
            {
                if (!ReadTriangles(Source, Vertices, SourceTriangles) ||
                    !ReadTriangles(Destination, Vertices, DestinationTriangles))
                {
                    Result.Value = default;
                    return;
                }

                var forward = MeasureDirection(SourceTriangles.AsArray(), DestinationTriangles.AsArray(), Nodes);
                var reverse = MeasureDirection(DestinationTriangles.AsArray(), SourceTriangles.AsArray(), Nodes);
                Result.Value = new Measurement(forward, reverse);
            }
        }

        private static bool ReadTriangles(Mesh.MeshData mesh, NativeList<Vector3> vertices, NativeList<Triangle> triangles)
        {
            triangles.Clear();
            if (mesh.vertexCount == 0 || mesh.subMeshCount == 0)
            {
                return false;
            }
            vertices.ResizeUninitialized(mesh.vertexCount);
            mesh.GetVertices(vertices.AsArray());
            var positions = vertices.AsArray();
            bool shortIndices = mesh.indexFormat == IndexFormat.UInt16;
            var indices16 = shortIndices ? mesh.GetIndexData<ushort>() : default;
            var indices32 = shortIndices ? default : mesh.GetIndexData<int>();
            for (int subMesh = 0; subMesh < mesh.subMeshCount; subMesh++)
            {
                var descriptor = mesh.GetSubMesh(subMesh);
                if (descriptor.topology != MeshTopology.Triangles)
                {
                    continue;
                }
                int end = descriptor.indexStart + descriptor.indexCount;
                for (int i = descriptor.indexStart; i + 2 < end; i += 3)
                {
                    int vertexBase = descriptor.baseVertex;
                    int a = vertexBase + (shortIndices ? indices16[i] : indices32[i]);
                    int b = vertexBase + (shortIndices ? indices16[i + 1] : indices32[i + 1]);
                    int c = vertexBase + (shortIndices ? indices16[i + 2] : indices32[i + 2]);
                    if ((uint)a >= (uint)positions.Length || (uint)b >= (uint)positions.Length || (uint)c >= (uint)positions.Length)
                    {
                        return false;
                    }
                    var pa = Position(positions[a]);
                    var pb = Position(positions[b]);
                    var pc = Position(positions[c]);
                    if (!all(isfinite(pa)) || !all(isfinite(pb)) || !all(isfinite(pc)))
                    {
                        return false;
                    }
                    var triangle = new Triangle(pa, pb, pc);
                    if (triangle.NormalSquared > 0)
                    {
                        triangles.Add(triangle);
                    }
                }
            }
            return triangles.Length > 0;
        }

        private static double3 Position(Vector3 vertex) => new(vertex.x, vertex.y, vertex.z);

        private static DirectedError MeasureDirection(NativeArray<Triangle> samples, NativeArray<Triangle> target, NativeList<Node> nodes)
        {
            BuildTree(target, nodes);
            var tree = nodes.AsArray();
            var error = new DirectedError();
            foreach (var triangle in samples)
            {
                // Three interior quadrature points, each representing one third of the triangle area.
                double weight = sqrt(triangle.NormalSquared) / 6;
                error.Add(NearestSquared(tree, target, (4 * triangle.A + triangle.B + triangle.C) / 6), weight);
                error.Add(NearestSquared(tree, target, (triangle.A + 4 * triangle.B + triangle.C) / 6), weight);
                error.Add(NearestSquared(tree, target, (triangle.A + triangle.B + 4 * triangle.C) / 6), weight);
            }
            return error;
        }

        internal struct DirectedError
        {
            internal double Area;
            internal double WeightedSquaredError;
            internal double MaxSquaredError;

            internal void Add(double squaredError, double weight)
            {
                Area += weight;
                WeightedSquaredError += weight * squaredError;
                MaxSquaredError = max(MaxSquaredError, squaredError);
            }

            internal void Combine(DirectedError other)
            {
                Area += other.Area;
                WeightedSquaredError += other.WeightedSquaredError;
                MaxSquaredError = max(MaxSquaredError, other.MaxSquaredError);
            }
        }

        private readonly struct Triangle
        {
            internal readonly double3 A;
            internal readonly double3 B;
            internal readonly double3 C;
            internal readonly double3 Normal;
            internal readonly double NormalSquared;
            internal double3 Min => min(A, min(B, C));
            internal double3 Max => max(A, max(B, C));

            internal Triangle(double3 a, double3 b, double3 c)
            {
                A = a;
                B = b;
                C = c;
                Normal = cross(b - a, c - a);
                NormalSquared = lengthsq(Normal);
            }

            internal double DistanceSquared(double3 point)
            {
                // The normal component of point - A/B/C drops out of these edge tests.
                if (dot(cross(B - A, point - A), Normal) >= 0 &&
                    dot(cross(C - B, point - B), Normal) >= 0 &&
                    dot(cross(A - C, point - C), Normal) >= 0)
                {
                    double heightNumerator = dot(point - A, Normal);
                    return heightNumerator * heightNumerator / NormalSquared;
                }
                return min(SegmentDistanceSquared(A, B, point),
                    min(SegmentDistanceSquared(B, C, point), SegmentDistanceSquared(C, A, point)));
            }

            private static double SegmentDistanceSquared(double3 start, double3 end, double3 point)
            {
                double3 edge = end - start;
                double3 offset = point - start;
                return lengthsq(offset - saturate(dot(offset, edge) / lengthsq(edge)) * edge);
            }
        }

        private struct Node
        {
            internal double3 Min;
            internal double3 Max;
            internal int Start;
            internal int Count;
            internal int FirstChild;

            internal double BoundSquared(double3 point) => lengthsq(point - clamp(point, Min, Max));
        }

        private readonly struct CentroidOrder : IComparer<Triangle>
        {
            private readonly int axis;

            internal CentroidOrder(int axis)
            {
                this.axis = axis;
            }

            public int Compare(Triangle a, Triangle b)
            {
                double x = a.A[axis] + a.B[axis] + a.C[axis];
                double y = b.A[axis] + b.B[axis] + b.C[axis];
                return x < y ? -1 : x > y ? 1 : 0;
            }
        }

        private static void BuildTree(NativeArray<Triangle> triangles, NativeList<Node> nodes)
        {
            const int leafSize = 8;
            nodes.Clear();
            nodes.Add(new Node { Count = triangles.Length });
            for (int index = 0; index < nodes.Length; index++)
            {
                var node = nodes[index];
                node.Min = triangles[node.Start].Min;
                node.Max = triangles[node.Start].Max;
                for (int i = node.Start + 1; i < node.Start + node.Count; i++)
                {
                    node.Min = min(node.Min, triangles[i].Min);
                    node.Max = max(node.Max, triangles[i].Max);
                }
                if (node.Count > leafSize)
                {
                    double3 span = node.Max - node.Min;
                    int axis = span.x >= span.y && span.x >= span.z ? 0 : span.y >= span.z ? 1 : 2;
                    triangles.GetSubArray(node.Start, node.Count).Sort(new CentroidOrder(axis));
                    int leftCount = node.Count / 2;
                    node.FirstChild = nodes.Length;
                    nodes.Add(new Node { Start = node.Start, Count = leftCount });
                    nodes.Add(new Node { Start = node.Start + leftCount, Count = node.Count - leftCount });
                }
                nodes[index] = node;
            }
        }

        private static double NearestSquared(NativeArray<Node> nodes, NativeArray<Triangle> triangles, double3 point)
        {
            double best = double.PositiveInfinity;
            // Median splits bound the depth to 31 levels for int-sized triangle counts.
            var pending = new FixedList512Bytes<int>();
            pending.Add(0);
            while (pending.Length != 0)
            {
                int index = pending[pending.Length - 1];
                pending.Length--;
                var node = nodes[index];
                if (node.BoundSquared(point) >= best)
                {
                    continue;
                }
                if (node.FirstChild == 0)
                {
                    for (int i = node.Start; i < node.Start + node.Count; i++)
                    {
                        best = min(best, triangles[i].DistanceSquared(point));
                    }
                }
                else
                {
                    int near = node.FirstChild;
                    int far = near + 1;
                    if (nodes[far].BoundSquared(point) < nodes[near].BoundSquared(point))
                    {
                        (near, far) = (far, near);
                    }
                    pending.Add(far);
                    pending.Add(near);
                }
            }
            return best;
        }
    }
}
