using Unity.Mathematics;
using Plane = Unity.Mathematics.Geometry.Plane;
namespace Meshia.MeshSimplification
{
    struct ErrorQuadric
    {
        public ErrorQuadric(Plane plane) : this(plane.NormalAndDistance, 1f) { }

        internal ErrorQuadric(float4 normalAndDistance, float weight)
        {
            float4 weighted = normalAndDistance * weight;
            m0 = weighted.x * normalAndDistance.x;
            m1 = weighted.x * normalAndDistance.y;
            m2 = weighted.x * normalAndDistance.z;
            m3 = weighted.x * normalAndDistance.w;

            m4 = weighted.y * normalAndDistance.y;
            m5 = weighted.y * normalAndDistance.z;
            m6 = weighted.y * normalAndDistance.w;

            m7 = weighted.z * normalAndDistance.z;
            m8 = weighted.z * normalAndDistance.w;

            m9 = weighted.w * normalAndDistance.w;

        }
        float m0;
        float m1;
        float m2;
        float m3;

        float m4;
        float m5;
        float m6;

        float m7;
        float m8;

        float m9;

        public static ErrorQuadric operator +(ErrorQuadric left, ErrorQuadric right) => new()
        {
            m0 = left.m0 + right.m0,
            m1 = left.m1 + right.m1,
            m2 = left.m2 + right.m2,
            m3 = left.m3 + right.m3,
            m4 = left.m4 + right.m4,
            m5 = left.m5 + right.m5,
            m6 = left.m6 + right.m6,
            m7 = left.m7 + right.m7,
            m8 = left.m8 + right.m8,
            m9 = left.m9 + right.m9
        };


        public static ErrorQuadric operator *(ErrorQuadric quadric, float weight) => new()
        {
            m0 = quadric.m0 * weight,
            m1 = quadric.m1 * weight,
            m2 = quadric.m2 * weight,
            m3 = quadric.m3 * weight,
            m4 = quadric.m4 * weight,
            m5 = quadric.m5 * weight,
            m6 = quadric.m6 * weight,
            m7 = quadric.m7 * weight,
            m8 = quadric.m8 * weight,
            m9 = quadric.m9 * weight,
        };

        public readonly float SolveOptimalPosition(float3 positionX, float3 positionY, out float3 position)
        {
            var determinant = Determinant1();
            if (determinant != 0)
            {
                position = new float3
                {
                    x = -1 / determinant * Determinant2(),
                    y = 1 / determinant * Determinant3(),
                    z = -1 / determinant * Determinant4(),
                };
                return ComputeError(position);
            }

            var midpoint = (positionX + positionY) * 0.5f;
            var errorX = ComputeError(positionX);
            var errorY = ComputeError(positionY);
            var errorMidpoint = ComputeError(midpoint);
            if (errorX < errorY)
            {
                if (errorX < errorMidpoint)
                {
                    position = positionX;
                    return errorX;
                }
            }
            else if (errorY < errorMidpoint)
            {
                position = positionY;
                return errorY;
            }
            position = midpoint;
            return errorMidpoint;
        }

        /// <summary>
        /// Determinant(0, 1, 2, 1, 4, 5, 2, 5, 7)
        /// </summary>
        /// <returns></returns>
        private readonly float Determinant1()
        {
            var det =
                m0 * m4 * m7 +
                m2 * m1 * m5 +
                m1 * m5 * m2 -
                m2 * m4 * m2 -
                m0 * m5 * m5 -
                m1 * m1 * m7;
            return det;
        }

        /// <summary>
        /// Determinant(1, 2, 3, 4, 5, 6, 5, 7, 8)
        /// </summary>
        /// <returns></returns>
        private readonly float Determinant2()
        {
            var det =
                m1 * m5 * m8 +
                m3 * m4 * m7 +
                m2 * m6 * m5 -
                m3 * m5 * m5 -
                m1 * m6 * m7 -
                m2 * m4 * m8;
            return det;
        }

        /// <summary>
        /// Determinant(0, 2, 3, 1, 5, 6, 2, 7, 8)
        /// </summary>
        /// <returns></returns>
        private readonly float Determinant3()
        {
            var det =
                m0 * m5 * m8 +
                m3 * m1 * m7 +
                m2 * m6 * m2 -
                m3 * m5 * m2 -
                m0 * m6 * m7 -
                m2 * m1 * m8;
            return det;
        }

        /// <summary>
        /// Determinant(0, 1, 3, 1, 4, 6, 2, 5, 8)
        /// </summary>
        /// <returns></returns>
        private readonly float Determinant4()
        {
            var det =
                m0 * m4 * m8 +
                m3 * m1 * m5 +
                m1 * m6 * m2 -
                m3 * m4 * m2 -
                m0 * m6 * m5 -
                m1 * m1 * m8;
            return det;
        }

        public readonly float ComputeError(float3 position)
        {
            var x = position.x;
            var y = position.y;
            var z = position.z;

            return m0 * x * x
                + 2 * m1 * x * y
                + 2 * m2 * x * z
                + 2 * m3 * x
                + m4 * y * y
                + 2 * m5 * y * z
                + 2 * m6 * y
                + m7 * z * z
                + 2 * m8 * z + m9;
        }
    }
}

