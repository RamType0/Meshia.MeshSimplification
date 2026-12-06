#nullable enable
using System.Collections;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace Meshia.MeshSimplification
{
    /// <summary>
    /// Provides static helpers for simplifying only the regions of a mesh enclosed by one or more <see cref="SimplificationBox"/> bounds.
    /// </summary>
    public static class BoxMeshSimplifier
    {
        /// <summary>
        /// Simplifies the given <paramref name="mesh"/> within <paramref name="simplificationBoxes"/> and writes the result to <paramref name="destination"/>.
        /// </summary>
        /// <param name="mesh">The mesh to simplify.</param>
        /// <param name="target">The simplification target for this mesh simplification.</param>
        /// <param name="options">The options for this mesh simplification.</param>
        /// <param name="simplificationBoxes">Optional local-space boxes restricting where simplification is allowed.</param>
        /// <param name="destination">The destination to write simplified mesh.</param>
        public static void Simplify(Mesh mesh, MeshSimplificationTarget target, MeshSimplifierOptions options, IReadOnlyList<SimplificationBox>? simplificationBoxes, Mesh destination)
            => MeshSimplifier.Simplify(mesh, target, options, null, destination, useMeshUtility: false, simplificationBoxes: simplificationBoxes);

        /// <summary>
        /// Simplifies the given <paramref name="mesh"/> within <paramref name="simplificationBoxes"/> and writes the result to <paramref name="destination"/>.
        /// </summary>
        /// <param name="mesh">The mesh to simplify.</param>
        /// <param name="target">The simplification target for this mesh simplification.</param>
        /// <param name="options">The options for this mesh simplification.</param>
        /// <param name="preserveBorderEdgesBoneIndices">Bone indices whose vertices should preserve border edges.</param>
        /// <param name="simplificationBoxes">Optional local-space boxes restricting where simplification is allowed.</param>
        /// <param name="destination">The destination to write simplified mesh.</param>
        public static void Simplify(Mesh mesh, MeshSimplificationTarget target, MeshSimplifierOptions options, BitArray? preserveBorderEdgesBoneIndices, IReadOnlyList<SimplificationBox>? simplificationBoxes, Mesh destination)
            => MeshSimplifier.Simplify(mesh, target, options, preserveBorderEdgesBoneIndices, destination, useMeshUtility: false, simplificationBoxes: simplificationBoxes);

        /// <summary>
        /// Simplifies multiple meshes in parallel within their respective <see cref="SimplificationBox"/> bounds.
        /// </summary>
        /// <param name="parameters">The batch of simplification parameters.</param>
        public static void SimplifyBatch(IReadOnlyList<(Mesh Mesh, MeshSimplificationTarget Target, MeshSimplifierOptions Options, BitArray? PreserveBorderEdgesBoneIndices, IReadOnlyList<SimplificationBox>? SimplificationBoxes, Mesh Destination)> parameters)
            => MeshSimplifier.SimplifyBatch(parameters, useMeshUtility: false);

        /// <summary>
        /// Asynchronously simplifies the given <paramref name="mesh"/> within <paramref name="simplificationBoxes"/> and writes the result to <paramref name="destination"/>.
        /// </summary>
        /// <param name="mesh">The mesh to simplify.</param>
        /// <param name="target">The simplification target for this mesh simplification.</param>
        /// <param name="options">The options for this mesh simplification.</param>
        /// <param name="simplificationBoxes">Optional local-space boxes restricting where simplification is allowed.</param>
        /// <param name="destination">The destination to write simplified mesh.</param>
        /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
        /// <returns>A task that represents the asynchronous mesh simplification operation.</returns>
        public static Task SimplifyAsync(Mesh mesh, MeshSimplificationTarget target, MeshSimplifierOptions options, IReadOnlyList<SimplificationBox>? simplificationBoxes, Mesh destination, CancellationToken cancellationToken = default)
            => MeshSimplifier.SimplifyAsync(mesh, target, options, null, destination, useMeshUtility: false, cancellationToken: cancellationToken, simplificationBoxes: simplificationBoxes);

        /// <summary>
        /// Asynchronously simplifies the given <paramref name="mesh"/> within <paramref name="simplificationBoxes"/> and writes the result to <paramref name="destination"/>.
        /// </summary>
        /// <param name="mesh">The mesh to simplify.</param>
        /// <param name="target">The simplification target for this mesh simplification.</param>
        /// <param name="options">The options for this mesh simplification.</param>
        /// <param name="preserveBorderEdgesBoneIndices">Bone indices whose vertices should preserve border edges.</param>
        /// <param name="simplificationBoxes">Optional local-space boxes restricting where simplification is allowed.</param>
        /// <param name="destination">The destination to write simplified mesh.</param>
        /// <param name="cancellationToken">The token to monitor for cancellation requests.</param>
        /// <returns>A task that represents the asynchronous mesh simplification operation.</returns>
        public static Task SimplifyAsync(Mesh mesh, MeshSimplificationTarget target, MeshSimplifierOptions options, BitArray? preserveBorderEdgesBoneIndices, IReadOnlyList<SimplificationBox>? simplificationBoxes, Mesh destination, CancellationToken cancellationToken = default)
            => MeshSimplifier.SimplifyAsync(mesh, target, options, preserveBorderEdgesBoneIndices, destination, useMeshUtility: false, cancellationToken: cancellationToken, simplificationBoxes: simplificationBoxes);
    }
}
