#nullable enable
using System;
using Unity.Mathematics;
using UnityEngine;

namespace Meshia.MeshSimplification
{
    /// <summary>
    /// Represents an oriented bounding box region in mesh local space within which simplification is allowed.
    /// </summary>
    [Serializable]
    public struct SimplificationBox : IEquatable<SimplificationBox>
    {
        /// <summary>
        /// Gets a unit cube <see cref="SimplificationBox"/> centered at the origin with zero rotation.
        /// </summary>
        public static SimplificationBox Default => new()
        {
            Center = Vector3.zero,
            Size = Vector3.one,
            Rotation = Vector3.zero,
        };

        /// <summary>
        /// The center of the box in mesh local space.
        /// </summary>
        public Vector3 Center;

        /// <summary>
        /// The full extents of the box along its local axes. Negative components are treated using their absolute values.
        /// </summary>
        public Vector3 Size;

        /// <summary>
        /// The orientation of the box as Euler angles in degrees, applied in ZXY order.
        /// </summary>
        public Vector3 Rotation;

        /// <summary>
        /// Determines whether the specified point in mesh local space lies inside or on the boundary of this box.
        /// </summary>
        /// <param name="point">The point in mesh local space to test.</param>
        /// <returns><see langword="true"/> if <paramref name="point"/> is inside or on the box; otherwise, <see langword="false"/>.</returns>
        /// <remarks>Negative components in <see cref="Size"/> are evaluated using their absolute values.</remarks>
        public readonly bool Contains(float3 point)
        {
            var offset = point - (float3)Center;
            var invRotation = math.inverse(quaternion.EulerZXY(math.radians(Rotation)));
            var local = math.mul(invRotation, offset);
            return math.all(math.abs(local) <= math.abs((float3)Size) * 0.5f);
        }

        public readonly override bool Equals(object? obj)
        {
            return obj is SimplificationBox box && Equals(box);
        }

        public readonly bool Equals(SimplificationBox other)
        {
            return Center.Equals(other.Center) &&
                   Size.Equals(other.Size) &&
                   Rotation.Equals(other.Rotation);
        }

        public readonly override int GetHashCode()
        {
            return HashCode.Combine(Center, Size, Rotation);
        }

        public static bool operator ==(SimplificationBox left, SimplificationBox right)
        {
            return left.Equals(right);
        }

        public static bool operator !=(SimplificationBox left, SimplificationBox right)
        {
            return !(left == right);
        }
    }
}
