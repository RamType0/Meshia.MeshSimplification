using System.Collections;
using System.Threading.Tasks;
using NUnit.Framework;
using Unity.Collections;
using Unity.Jobs;
using UnityEngine;

namespace Meshia.MeshSimplification.Tests
{
    public class MeshSimplifierApiTests
    {
        [TestCase(false)]
        [TestCase(true)]
        public void SimplifyNormalizesOutputDirectionsAndPreservesTangentSign(bool useBarycentricInterpolation)
        {
            var source = new Mesh();
            var destination = new Mesh();
            try
            {
                source.vertices = new[]
                {
                    Vector3.zero, Vector3.right, new Vector3(1f, 1f, 0f), Vector3.up,
                    new Vector3(0.5f, 0.5f, 0.1f),
                };
                source.triangles = new[] { 0, 1, 4, 1, 2, 4, 2, 3, 4, 3, 0, 4 };
                source.normals = System.Array.ConvertAll(source.vertices, _ => Vector3.forward * 2f);
                source.tangents = System.Array.ConvertAll(source.vertices, _ => new Vector4(3f, 0f, 0f, -1f));

                var options = MeshSimplifierOptions.Default;
                options.PreserveBorderEdges = true;
                options.UseBarycentricCoordinateInterpolation = useBarycentricInterpolation;
                var target = new MeshSimplificationTarget
                {
                    Kind = MeshSimplificationTargetKind.AbsoluteTriangleCount,
                    Value = 2,
                };
                MeshSimplifier.Simplify(source, target, options, destination);

                Assert.That(destination.triangles.Length, Is.EqualTo(6));
                Assert.That(destination.vertexCount, Is.LessThan(source.vertexCount));
                var normals = destination.normals;
                var tangents = destination.tangents;
                Assert.That(normals.Length, Is.EqualTo(destination.vertexCount));
                Assert.That(tangents.Length, Is.EqualTo(destination.vertexCount));
                for (int vertex = 0; vertex < destination.vertexCount; vertex++)
                {
                    Assert.That(Vector3.Distance(normals[vertex], Vector3.forward), Is.LessThan(1e-5f));
                    Assert.That(Vector4.Distance(tangents[vertex], new Vector4(1f, 0f, 0f, -1f)), Is.LessThan(1e-5f));
                }
            }
            finally
            {
                Object.DestroyImmediate(source);
                Object.DestroyImmediate(destination);
            }
        }

        // Exercise all entry points and ensure the opt-in does not affect public calls.
        [TestCase("sync")]
        [TestCase("batch")]
        [TestCase("async")]
        public async Task UnreadableMeshesRequireExplicitEditorAccess(string entryPoint)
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

        /// <summary>Returns Unity’s shared primitive mesh without retaining the temporary GameObject.</summary>
        static Mesh GetPrimitiveMesh(PrimitiveType type)
        {
            var gameObject = GameObject.CreatePrimitive(type);
            var mesh = gameObject.GetComponent<MeshFilter>().sharedMesh;
            Object.Destroy(gameObject);
            return mesh;
        }

        [Test]
        public async Task SimplifyAsyncReducesPrimitiveToTargetVertexCount()
        {
            var mesh = GetPrimitiveMesh(PrimitiveType.Sphere);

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

        [Test]
        public async Task ScheduledSimplificationReachesSuccessiveVertexTargets()
        {
            var allocator = Allocator.Persistent;
            var mesh = GetPrimitiveMesh(PrimitiveType.Capsule);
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

        [Test]
        public async Task SimplifyAsyncReachesVertexTargetWithDuplicatedSubMeshes()
        {
            var mesh = Object.Instantiate(GetPrimitiveMesh(PrimitiveType.Cylinder));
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
            Assert.LessOrEqual(simplifiedMesh.vertexCount, mesh.vertexCount * 0.5f);
            Object.Destroy(mesh);
            Object.Destroy(simplifiedMesh);
        }
    }
}
