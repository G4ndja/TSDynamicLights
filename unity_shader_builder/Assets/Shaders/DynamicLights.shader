Shader "Hidden/TSDynamicLights/Deferred"
{
    Properties
    {
        _DLShadowMap ("Board Shadow Map", Cube) = "" {}
        _DLMiniatureShadowMap ("Miniature Shadow Map", Cube) = "" {}
    }
    SubShader
    {
        Cull Off ZWrite Off ZTest Always
        Blend One One
        ColorMask RGB

        Pass
        {
            CGPROGRAM
            #pragma target 4.5
            #pragma vertex LightVertex
            #pragma fragment LightPixel
            #include "UnityCG.cginc"

            UNITY_DECLARE_DEPTH_TEXTURE(_CameraDepthTexture);
            sampler2D _CameraGBufferTexture0;
            sampler2D _CameraGBufferTexture1;
            sampler2D _CameraGBufferTexture2;
            sampler2D _DLMiniatureReceivers;
            UNITY_DECLARE_TEXCUBE(_DLShadowMap);
            UNITY_DECLARE_TEXCUBE(_DLMiniatureShadowMap);
            float4x4 _DLInvViewProj;
            float4 _DLRect;
            float4 _DLPositionRange;
            float4 _DLDirectionCone;
            float4 _DLColor;
            float4 _DLShadow; // mode, inverse resolution, emitter radius, distance fade
            float4 _DLMiniatureShadow; // miniature stepSize (2/res), populated 6-bit face mask, miniature res, 0
            float4 _DLTorchOffset; // movement from the cached shadow origin, shadow correction enabled
            float _DLReceiversActive;

            struct FragmentInput
            {
                float4 position : SV_POSITION;
                float2 ndc : TEXCOORD0;
            };

            FragmentInput LightVertex(uint index : SV_VertexID)
            {
                const float2 corners[6] = {
                    float2(0,0), float2(0,1), float2(1,0),
                    float2(1,0), float2(0,1), float2(1,1)
                };
                FragmentInput output;
                output.ndc = lerp(_DLRect.xy, _DLRect.zw, corners[index]) * 2.0 - 1.0;
                // The projected rectangle is in camera viewport space. A flipped
                // camera target flips the raster position as well.
                output.position = float4(output.ndc.x, output.ndc.y * _ProjectionParams.x, 0, 1);
                return output;
            }

            float3 ReconstructWorld(float2 ndc, float depth)
            {
                #if !defined(UNITY_REVERSED_Z)
                    depth = lerp(UNITY_NEAR_CLIP_VALUE, 1.0, depth);
                #endif
                float4 world = mul(_DLInvViewProj, float4(ndc, depth, 1.0));
                return world.xyz * rcp(world.w);
            }

            // 6-point hexagonal contact guard ring + 4-point outer spiral = 11-tap search
            // with early-out for BOTH fully lit (0/11) and full umbra (11/11) pixels.
            static const float2 HexRing[6] = {
                float2( 1.0000,  0.0000), float2( 0.5000,  0.8660),
                float2(-0.5000,  0.8660), float2(-1.0000,  0.0000),
                float2(-0.5000, -0.8660), float2( 0.5000, -0.8660)
            };

            static const float2 OuterQuad[4] = {
                float2( 0.7071,  0.7071), float2(-0.7071,  0.7071),
                float2(-0.7071, -0.7071), float2( 0.7071, -0.7071)
            };

            // 12-tap Golden-Angle Vogel disk: xy = disk offset, z = normalized Gaussian weight (sum == 1.0), w = length(xy).
            static const float4 Vogel12[12] = {
                float4( 0.2041,  0.0000, 0.16424, 0.20410),
                float4(-0.2607,  0.2388, 0.14195, 0.35354),
                float4( 0.0399, -0.4547, 0.12269, 0.45645),
                float4( 0.3282,  0.4280, 0.10604, 0.53935),
                float4(-0.6030, -0.1068, 0.09165, 0.61238),
                float4( 0.5712, -0.3634, 0.07921, 0.67700),
                float4(-0.1911,  0.7107, 0.06847, 0.73594),
                float4(-0.3642, -0.7017, 0.05917, 0.79059),
                float4( 0.7906,  0.2887, 0.05114, 0.84166),
                float4(-0.8224,  0.3395, 0.04420, 0.88972),
                float4( 0.3965, -0.8472, 0.03821, 0.93539),
                float4( 0.2930,  0.9341, 0.03303, 0.97897)
            };

            // Face-aligned continuous orthonormal basis: strictly non-singular (|dot(faceU, dir)| <= 0.707)
            // with zero sign flips anywhere inside a cubemap face (floor, walls, or ceiling).
            void BuildFaceBasis(float3 dir, float3 faceU, out float3 tangent, out float3 bitangent)
            {
                tangent = normalize(faceU - dir * dot(faceU, dir));
                bitangent = cross(dir, tangent);
            }

            // Match the cubemap sampler's face axes, top-left UV origin, and Unity CubemapFace bit index.
            void GetCubeFaceFrame(float3 dir, out float2 facePos, out float3 normal, out float3 u, out float3 v, out uint faceBit)
            {
                float3 magnitude = abs(dir);
                if (magnitude.z >= max(magnitude.x, magnitude.y))
                {
                    float side = dir.z >= 0.0 ? 1.0 : -1.0;
                    facePos = float2(side * dir.x, -dir.y) * rcp(magnitude.z);
                    normal = float3(0.0, 0.0, side);
                    u = float3(side, 0.0, 0.0);
                    v = float3(0.0, -1.0, 0.0);
                    faceBit = dir.z >= 0.0 ? 16u : 32u;
                }
                else if (magnitude.y >= magnitude.x)
                {
                    float side = dir.y >= 0.0 ? 1.0 : -1.0;
                    facePos = float2(dir.x, side * dir.z) * rcp(magnitude.y);
                    normal = float3(0.0, side, 0.0);
                    u = float3(1.0, 0.0, 0.0);
                    v = float3(0.0, 0.0, side);
                    faceBit = dir.y >= 0.0 ? 4u : 8u;
                }
                else
                {
                    float side = dir.x >= 0.0 ? 1.0 : -1.0;
                    facePos = float2(-side * dir.z, -dir.y) * rcp(magnitude.x);
                    normal = float3(side, 0.0, 0.0);
                    u = float3(0.0, 0.0, -side);
                    v = float3(0.0, -1.0, 0.0);
                    faceBit = dir.x >= 0.0 ? 1u : 2u;
                }
            }

            float RawDepth(float3 direction, uint miniatureFaceMask)
            {
                float d = UNITY_SAMPLE_TEXCUBE_LOD(_DLShadowMap, direction, 0).r;
                [branch] if (miniatureFaceMask != 0u)
                {
                    float3 a = abs(direction);
                    uint bit;
                    if (a.z >= max(a.x, a.y)) bit = direction.z >= 0.0 ? 16u : 32u;
                    else if (a.y >= a.x) bit = direction.y >= 0.0 ? 4u : 8u;
                    else bit = direction.x >= 0.0 ? 1u : 2u;
                    if ((miniatureFaceMask & bit) != 0u)
                        d = min(d, UNITY_SAMPLE_TEXCUBE_LOD(_DLMiniatureShadowMap, direction, 0).r);
                }
                return d;
            }

            float RawDepthInterior(float3 direction, bool sampleMiniature)
            {
                float d = UNITY_SAMPLE_TEXCUBE_LOD(_DLShadowMap, direction, 0).r;
                if (sampleMiniature)
                    d = min(d, UNITY_SAMPLE_TEXCUBE_LOD(_DLMiniatureShadowMap, direction, 0).r);
                return d;
            }

            // Fast tangent-plane depth projection using precomputed (nT, nB) = (dot(normal, tangent), dot(normal, bitangent)).
            float ReceiverDistanceFast(float depth, float cosine, float nT, float nB,
                float ox, float oy, float invTapLen, float angularStep)
            {
                float hitCos = (cosine - (ox * nT + oy * nB)) * invTapLen;
                float rawScale = cosine * rcp(max(0.001, hitCos));
                float maxDelta = min(0.14, 2.2 * angularStep + 0.004);
                return depth * clamp(rawScale, 1.0 - maxDelta * 1.5, 1.0 + maxDelta);
            }

            // Fast interior-face D3D11 Gather tap: skips GetCubeFaceFrame, border check, and face-bit check.
            float BilinearInteriorTap(float3 tap, float refSq, float miniRefSq, bool sampleMiniature,
                float3 faceNormal, float3 faceU, float3 faceV, float cubeRes, float miniRes)
            {
                float invMaj = rcp(abs(dot(tap, faceNormal)));
                float2 facePos = float2(dot(tap, faceU), dot(tap, faceV)) * invMaj;
                float2 texelPos = (facePos * 0.5 + 0.5) * cubeRes - 0.5;
                float2 blend = frac(texelPos);
                #if defined(SHADER_API_D3D11)
                float4 cmp = step(refSq, _DLShadowMap.Gather(sampler_DLShadowMap, tap));
                float vis = lerp(lerp(cmp.w, cmp.z, blend.x), lerp(cmp.x, cmp.y, blend.x), blend.y);
                if (sampleMiniature && vis > 0.0)
                {
                    float2 mTexel = (facePos * 0.5 + 0.5) * miniRes - 0.5;
                    float2 mBlend = frac(mTexel);
                    float4 mCmp = step(miniRefSq, _DLMiniatureShadowMap.Gather(sampler_DLMiniatureShadowMap, tap));
                    float mVis = lerp(lerp(mCmp.w, mCmp.z, mBlend.x), lerp(mCmp.x, mCmp.y, mBlend.x), mBlend.y);
                    vis = min(vis, mVis);
                }
                return vis;
                #else
                float stepSize = 2.0 * rcp(cubeRes);
                float2 corner = (floor(texelPos) + 0.5) * stepSize - 1.0;
                float3 topLeft = faceNormal + corner.x * faceU + corner.y * faceV;
                float3 right = faceU * stepSize;
                float3 down = faceV * stepSize;
                float c00 = step(refSq, UNITY_SAMPLE_TEXCUBE_LOD(_DLShadowMap, topLeft, 0).r);
                float c10 = step(refSq, UNITY_SAMPLE_TEXCUBE_LOD(_DLShadowMap, topLeft + right, 0).r);
                float c01 = step(refSq, UNITY_SAMPLE_TEXCUBE_LOD(_DLShadowMap, topLeft + down, 0).r);
                float c11 = step(refSq, UNITY_SAMPLE_TEXCUBE_LOD(_DLShadowMap, topLeft + right + down, 0).r);
                float vis = lerp(lerp(c00, c10, blend.x), lerp(c01, c11, blend.x), blend.y);
                if (sampleMiniature && vis > 0.0)
                {
                    float miniStep = _DLMiniatureShadow.x;
                    float2 mTexel = (facePos * 0.5 + 0.5) * miniRes - 0.5;
                    float2 mBlend = frac(mTexel);
                    float2 mCorner = (floor(mTexel) + 0.5) * miniStep - 1.0;
                    float3 mTopLeft = faceNormal + mCorner.x * faceU + mCorner.y * faceV;
                    float3 mRight = faceU * miniStep;
                    float3 mDown = faceV * miniStep;
                    float m00 = step(miniRefSq, UNITY_SAMPLE_TEXCUBE_LOD(_DLMiniatureShadowMap, mTopLeft, 0).r);
                    float m10 = step(miniRefSq, UNITY_SAMPLE_TEXCUBE_LOD(_DLMiniatureShadowMap, mTopLeft + mRight, 0).r);
                    float m01 = step(miniRefSq, UNITY_SAMPLE_TEXCUBE_LOD(_DLMiniatureShadowMap, mTopLeft + mDown, 0).r);
                    float m11 = step(miniRefSq, UNITY_SAMPLE_TEXCUBE_LOD(_DLMiniatureShadowMap, mTopLeft + mRight + mDown, 0).r);
                    float mVis = lerp(lerp(m00, m10, mBlend.x), lerp(m01, m11, mBlend.x), mBlend.y);
                    vis = min(vis, mVis);
                }
                return vis;
                #endif
            }

            // General seam-safe Gather / 4-tap cube-face bilinear PCF for pixels near cubemap face borders.
            float BilinearTapVisibility(float3 direction, float refSq, float miniRefSq, uint miniatureFaceMask, float cubeRes, float stepSize)
            {
                float2 facePos;
                float3 normal, u, v;
                uint faceBit;
                GetCubeFaceFrame(direction, facePos, normal, u, v, faceBit);

                float2 texelPos = (facePos * 0.5 + 0.5) * cubeRes - 0.5;
                float2 blend = frac(texelPos);
                float vis;
                #if defined(SHADER_API_D3D11)
                if (all(texelPos >= 0.0) && all(texelPos < cubeRes - 1.0))
                {
                    float4 cmp = step(refSq, _DLShadowMap.Gather(sampler_DLShadowMap, direction));
                    vis = lerp(lerp(cmp.w, cmp.z, blend.x), lerp(cmp.x, cmp.y, blend.x), blend.y);
                }
                else
                #endif
                {
                    float2 corner = (floor(texelPos) + 0.5) * stepSize - 1.0;
                    float3 topLeft = normal + corner.x * u + corner.y * v;
                    float3 right = u * stepSize;
                    float3 down = v * stepSize;
                    float c00 = step(refSq, UNITY_SAMPLE_TEXCUBE_LOD(_DLShadowMap, topLeft, 0).r);
                    float c10 = step(refSq, UNITY_SAMPLE_TEXCUBE_LOD(_DLShadowMap, topLeft + right, 0).r);
                    float c01 = step(refSq, UNITY_SAMPLE_TEXCUBE_LOD(_DLShadowMap, topLeft + down, 0).r);
                    float c11 = step(refSq, UNITY_SAMPLE_TEXCUBE_LOD(_DLShadowMap, topLeft + right + down, 0).r);
                    vis = lerp(lerp(c00, c10, blend.x), lerp(c01, c11, blend.x), blend.y);
                }

                [branch] if ((miniatureFaceMask & faceBit) != 0u && vis > 0.0)
                {
                    float miniRes = _DLMiniatureShadow.z;
                    float miniStep = _DLMiniatureShadow.x;
                    float2 mTexel = (facePos * 0.5 + 0.5) * miniRes - 0.5;
                    float2 mBlend = frac(mTexel);
                    float mVis;
                    #if defined(SHADER_API_D3D11)
                    if (all(mTexel >= 0.0) && all(mTexel < miniRes - 1.0))
                    {
                        float4 mCmp = step(miniRefSq, _DLMiniatureShadowMap.Gather(sampler_DLMiniatureShadowMap, direction));
                        mVis = lerp(lerp(mCmp.w, mCmp.z, mBlend.x), lerp(mCmp.x, mCmp.y, mBlend.x), mBlend.y);
                    }
                    else
                    #endif
                    {
                        float2 mCorner = (floor(mTexel) + 0.5) * miniStep - 1.0;
                        float3 mTopLeft = normal + mCorner.x * u + mCorner.y * v;
                        float3 mRight = u * miniStep;
                        float3 mDown = v * miniStep;
                        float m00 = step(miniRefSq, UNITY_SAMPLE_TEXCUBE_LOD(_DLMiniatureShadowMap, mTopLeft, 0).r);
                        float m10 = step(miniRefSq, UNITY_SAMPLE_TEXCUBE_LOD(_DLMiniatureShadowMap, mTopLeft + mRight, 0).r);
                        float m01 = step(miniRefSq, UNITY_SAMPLE_TEXCUBE_LOD(_DLMiniatureShadowMap, mTopLeft + mDown, 0).r);
                        float m11 = step(miniRefSq, UNITY_SAMPLE_TEXCUBE_LOD(_DLMiniatureShadowMap, mTopLeft + mRight + mDown, 0).r);
                        mVis = lerp(lerp(m00, m10, mBlend.x), lerp(m01, m11, mBlend.x), mBlend.y);
                    }
                    vis = min(vis, mVis);
                }
                return vis;
            }

            float Visibility(float3 direction, float depth, float3 normal, float cosine, uint miniatureFaceMask)
            {
                float result = 1.0;
                [branch] if (_DLShadow.x >= 0.5)
                {
                    float texel = 2.0 * _DLShadow.y;
                    float cubeRes = rcp(max(1e-5, _DLShadow.y));
                    float miniTexel = miniatureFaceMask != 0u ? max(texel, _DLMiniatureShadow.x) : texel;
                    float baseBias = min(0.02, 0.008 + depth * 0.015);
                    float bias = baseBias + min(0.10, depth * texel) * (1.0 - cosine);
                    float miniBias = baseBias + min(0.10, depth * miniTexel) * (1.0 - cosine);
                    float threshold = max(0.0, depth - bias);
                    [branch] if (_DLShadow.x < 1.5)
                    {
                        float boardDepth = UNITY_SAMPLE_TEXCUBE_LOD(_DLShadowMap, direction, 0).r;
                        result = step(threshold * threshold, boardDepth);
                        [branch] if (miniatureFaceMask != 0u && result > 0.0)
                        {
                            float3 a = abs(direction);
                            uint bit = a.z >= max(a.x, a.y) ? (direction.z >= 0.0 ? 16u : 32u)
                                     : (a.y >= a.x ? (direction.y >= 0.0 ? 4u : 8u) : (direction.x >= 0.0 ? 1u : 2u));
                            if ((miniatureFaceMask & bit) != 0u)
                            {
                                float miniThreshold = max(0.0, depth - miniBias);
                                result = step(miniThreshold * miniThreshold, UNITY_SAMPLE_TEXCUBE_LOD(_DLMiniatureShadowMap, direction, 0).r);
                            }
                        }
                    }
                    else
                    {
                        float2 centerFacePos;
                        float3 faceNormal, faceU, faceV;
                        uint centerFaceBit;
                        GetCubeFaceFrame(direction, centerFacePos, faceNormal, faceU, faceV, centerFaceBit);
                        bool centerHasMini = (miniatureFaceMask & centerFaceBit) != 0u;

                        float3 tangent, bitangent;
                        BuildFaceBasis(direction, faceU, tangent, bitangent);
                        float nT = dot(normal, tangent);
                        float nB = dot(normal, bitangent);

                        // Keep minimum filter & guard radii scaled to miniature texels when sampling a 512 miniature
                        // map alongside a 1024/2048 board map so miniature shadows never alias or under-bias.
                        float filterTexel = centerHasMini ? miniTexel : texel;
                        float minRadius = 1.72 * filterTexel;
                        float maxRadius = min(0.03125, 10.0 * filterTexel);
                        float maxSearch = _DLShadow.z * 1.35 * max(0.0, depth - 0.30) / (max(depth, 0.30) * 0.30);
                        float search = clamp(maxSearch * 1.12, 2.75 * filterTexel, maxRadius * 1.12);
                        float guardRadius = 2.25 * filterTexel;

                        // Almost all pixels lie well inside a single cubemap face: hoist face-frame and seam checks
                        // out of the 11 blocker taps and 12 Gather taps.
                        float safeMargin = max(search, maxRadius) * 2.2 + max(texel, _DLMiniatureShadow.x) * 1.5;
                        bool interior = all(abs(centerFacePos) < 1.0 - safeMargin);

                        float blockers = 0.0;
                        float blockerDepth = 0.0;
                        float searchBias = centerHasMini ? miniBias : bias;

                        {
                            float centerDepth = interior
                                ? RawDepthInterior(direction, centerHasMini)
                                : RawDepth(direction, miniatureFaceMask);
                            float cThresh = max(0.0, depth - searchBias);
                            if (centerDepth < cThresh * cThresh)
                            {
                                blockerDepth += sqrt(max(0.0, centerDepth));
                                blockers += 1.0;
                            }
                        }

                        float guardInvLen = rsqrt(1.0 + guardRadius * guardRadius);
                        [unroll] for (int g = 0; g < 6; ++g)
                        {
                            float ox = guardRadius * HexRing[g].x;
                            float oy = guardRadius * HexRing[g].y;
                            float3 tap = (direction + ox * tangent + oy * bitangent) * guardInvLen;
                            float radialDepth = interior
                                ? RawDepthInterior(tap, centerHasMini)
                                : RawDepth(tap, miniatureFaceMask);
                            float reference = max(0.0, ReceiverDistanceFast(depth, cosine, nT, nB, ox, oy, guardInvLen, guardRadius) - searchBias);
                            if (radialDepth < reference * reference)
                            {
                                blockerDepth += sqrt(max(0.0, radialDepth));
                                blockers += 1.0;
                            }
                        }

                        float searchInvLen = rsqrt(1.0 + search * search);
                        [unroll] for (int j = 0; j < 4; ++j)
                        {
                            float ox = search * OuterQuad[j].x;
                            float oy = search * OuterQuad[j].y;
                            float3 tap = (direction + ox * tangent + oy * bitangent) * searchInvLen;
                            float radialDepth = interior
                                ? RawDepthInterior(tap, centerHasMini)
                                : RawDepth(tap, miniatureFaceMask);
                            float reference = max(0.0, ReceiverDistanceFast(depth, cosine, nT, nB, ox, oy, searchInvLen, search) - searchBias);
                            if (radialDepth < reference * reference)
                            {
                                blockerDepth += sqrt(max(0.0, radialDepth));
                                blockers += 1.0;
                            }
                        }

                        // ~60% of pixels are fully lit and ~35% are deep inside solid shadow (behind walls/props).
                        // Exiting early on BOTH skips the 12-Gather filter on ~95% of the screen.
                        [branch] if (blockers >= 11.0)
                        {
                            result = 0.0;
                        }
                        else if (blockers > 0.0)
                        {
                            float blocker = blockerDepth * rcp(blockers);
                            float penumbraAngle = _DLShadow.z * 1.35 * max(0.0, depth - blocker) / (max(blocker, 0.08) * depth);
                            float radius = min(sqrt(minRadius * minRadius + penumbraAngle * penumbraAngle), maxRadius);
                            float subTexelBias = bias + depth * texel * (1.0 - cosine) * 0.65;
                            float miniSubTexelBias = miniBias + depth * miniTexel * (1.0 - cosine) * 0.65;

                            float lightSum = 0.0;
                            [branch] if (interior)
                            {
                                float miniRes = _DLMiniatureShadow.z;
                                [unroll] for (int k = 0; k < 12; ++k)
                                {
                                    float4 vogel = Vogel12[k];
                                    float ox = radius * vogel.x;
                                    float oy = radius * vogel.y;
                                    float stepLen = radius * vogel.w;
                                    float invLen = rsqrt(1.0 + stepLen * stepLen);
                                    float3 tap = (direction + ox * tangent + oy * bitangent) * invLen;
                                    float projDist = ReceiverDistanceFast(depth, cosine, nT, nB, ox, oy, invLen, stepLen);
                                    float refDist = max(0.0, projDist - subTexelBias);
                                    float miniRefDist = max(0.0, projDist - miniSubTexelBias);
                                    lightSum += vogel.z * BilinearInteriorTap(tap, refDist * refDist, miniRefDist * miniRefDist,
                                        centerHasMini, faceNormal, faceU, faceV, cubeRes, miniRes);
                                }
                            }
                            else
                            {
                                [unroll] for (int k = 0; k < 12; ++k)
                                {
                                    float4 vogel = Vogel12[k];
                                    float ox = radius * vogel.x;
                                    float oy = radius * vogel.y;
                                    float stepLen = radius * vogel.w;
                                    float invLen = rsqrt(1.0 + stepLen * stepLen);
                                    float3 tap = (direction + ox * tangent + oy * bitangent) * invLen;
                                    float projDist = ReceiverDistanceFast(depth, cosine, nT, nB, ox, oy, invLen, stepLen);
                                    float refDist = max(0.0, projDist - subTexelBias);
                                    float miniRefDist = max(0.0, projDist - miniSubTexelBias);
                                    lightSum += vogel.z * BilinearTapVisibility(tap, refDist * refDist, miniRefDist * miniRefDist,
                                        miniatureFaceMask, cubeRes, texel);
                                }
                            }
                            result = lightSum;
                        }
                    }
                }
                return result;
            }

            float4 LightPixel(FragmentInput input) : SV_Target
            {
                // Unity's depth and GBuffer textures always use bottom-up viewport UVs [0..1],
                // matching ComputeNonStereoScreenPos regardless of graphics API or target flip.
                float2 uv = input.ndc * 0.5 + 0.5;
                float depth = SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, uv);
                #if defined(UNITY_REVERSED_Z)
                    clip(depth - 1e-6);
                #else
                    clip(0.999999 - depth);
                #endif
                float3 world = ReconstructWorld(input.ndc, depth);
                float3 offset = world - _DLPositionRange.xyz;
                float r2 = dot(offset, offset);
                float maxRange2 = _DLPositionRange.w * _DLPositionRange.w;
                clip(maxRange2 - r2);
                float invDistance = rsqrt(max(1e-6, r2));
                float distance = r2 * invDistance;
                float3 fromLight = offset * invDistance;
                float cone = 1.0;
                [branch] if (_DLDirectionCone.w > -1.0)
                {
                    float directionCos = dot(fromLight, _DLDirectionCone.xyz);
                    clip(directionCos - _DLDirectionCone.w);
                    cone = smoothstep(_DLDirectionCone.w, lerp(_DLDirectionCone.w, 1.0, 0.23), directionCos);
                }

                float3 surfaceNormal = tex2D(_CameraGBufferTexture2, uv).xyz * 2.0 - 1.0;
                float normalLength = dot(surfaceNormal, surfaceNormal);
                clip(normalLength - 0.1);
                surfaceNormal *= rsqrt(normalLength);
                float cosine = dot(surfaceNormal, -fromLight);
                clip(cosine - 0.001);

                float edge = saturate(1.0 - r2 * rcp(maxRange2));
                float falloff = edge * edge * rcp(1.0 + r2 * 0.24);
                float unshadowedWeight = _DLColor.a * cone * cosine * falloff;
                clip(unshadowedWeight - 0.0006);

                float shadow = 1.0;
                [branch] if (_DLShadow.x > 0.5 && _DLShadow.w < 0.999)
                {
                    float3 shadowRay = fromLight;
                    float shadowDistance = distance;
                    float shadowCosine = cosine;
                    [branch] if (_DLTorchOffset.w > 0.5)
                    {
                        float3 shadowOffset = offset + _DLTorchOffset.xyz;
                        float s2 = dot(shadowOffset, shadowOffset);
                        float invS = rsqrt(max(1e-6, s2));
                        shadowDistance = s2 * invS;
                        shadowRay = shadowOffset * invS;
                        shadowCosine = clamp(dot(surfaceNormal, -shadowRay), 0.001, 1.0);
                    }
                    // Live miniature surfaces use scene geometry only. Their previous poses can still
                    // cast on the board, but cannot intermittently darken an already moved figure.
                    uint miniatureFaceMask = (uint)(_DLMiniatureShadow.y + 0.5);
                    [branch] if (miniatureFaceMask != 0u && _DLReceiversActive > 0.5)
                    {
                        if (tex2D(_DLMiniatureReceivers, uv).r >= 0.5)
                            miniatureFaceMask = 0u;
                    }
                    shadow = lerp(Visibility(shadowRay, shadowDistance, surfaceNormal, shadowCosine, miniatureFaceMask),
                        1.0, _DLShadow.w);
                    clip(unshadowedWeight * shadow - 0.0003);
                }

                float3 diffuse = tex2D(_CameraGBufferTexture0, uv).rgb;
                float4 spec = tex2D(_CameraGBufferTexture1, uv);
                float3 brdf = diffuse;
                [branch] if (any(spec.rgb > 0.001))
                {
                    float3 view = normalize(_WorldSpaceCameraPos - world);
                    float3 halfVector = normalize(view - fromLight + 1e-5);
                    float nDotH = dot(surfaceNormal, halfVector);
                    if (nDotH > 0.0)
                        brdf += spec.rgb * pow(nDotH, lerp(8.0, 96.0, spec.a));
                }
                return float4(brdf * _DLColor.rgb * (unshadowedWeight * shadow), 0);
            }
            ENDCG
        }

        Pass
        {
            Name "MINIATURE_DEPTH"
            Cull Off
            ZWrite On
            ZTest LEqual
            Blend Off
            ColorMask R

            CGPROGRAM
            #pragma target 4.5
            #pragma vertex MiniatureVertex
            #pragma fragment MiniatureDepth
            #include "UnityCG.cginc"

            struct MiniatureInput
            {
                float4 position : SV_POSITION;
                float3 fromLight : TEXCOORD0;
            };

            MiniatureInput MiniatureVertex(float4 vertex : POSITION)
            {
                MiniatureInput result;
                result.position = UnityObjectToClipPos(vertex);
                result.fromLight = mul(unity_ObjectToWorld, vertex).xyz - _WorldSpaceCameraPos;
                return result;
            }

            float4 MiniatureDepth(MiniatureInput input) : SV_Target
            {
                float d2 = dot(input.fromLight, input.fromLight);
                return float4(d2, 0.0, 0.0, 0.0);
            }
            ENDCG
        }

        Pass
        {
            Name "MINIATURE_RECEIVER"
            Cull Off
            ZWrite Off
            ZTest Always
            Blend Off
            ColorMask R

            CGPROGRAM
            #pragma target 4.5
            #pragma vertex ReceiverVertex
            #pragma fragment ReceiverPixel
            #include "UnityCG.cginc"

            UNITY_DECLARE_DEPTH_TEXTURE(_CameraDepthTexture);
            float4 _DLReceiverSize;

            float4 ReceiverVertex(float4 vertex : POSITION) : SV_POSITION
            {
                return UnityObjectToClipPos(vertex);
            }

            float4 ReceiverPixel(float4 position : SV_POSITION) : SV_Target
            {
                // Rendering into an offscreen RT aligns SV_POSITION.y with _CameraDepthTexture UVs
                // on both D3D11 (flipped clip Y + top-left raster) and OpenGL (bottom-left raster).
                float2 uv = position.xy * _DLReceiverSize.xy;
                float depth = SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, uv);
                clip(max(2.0e-6, abs(depth) * 0.0005) - abs(depth - position.z));
                return 1;
            }
            ENDCG
        }

        Pass
        {
            Name "BOARD_DEPTH"
            Cull Off
            ZWrite On
            ZTest LEqual
            Blend Off
            ColorMask R

            CGPROGRAM
            #pragma target 4.5
            #pragma vertex BoardVertex
            #pragma fragment BoardDepth
            #include "UnityCG.cginc"

            struct InstanceMatrix
            {
                float4 Col0;
                float4 Col1;
                float4 Col2;
                float4 Col3;
            };

            StructuredBuffer<InstanceMatrix> TS_Zone_MasterTransformBuffer;
            int TS_Zone_AssetMeshRendererOffset;

            struct BoardInput
            {
                float4 position : SV_POSITION;
                float3 fromLight : TEXCOORD0;
            };

            BoardInput BoardVertex(float4 vertex : POSITION, uint instanceId : SV_InstanceID)
            {
                InstanceMatrix m = TS_Zone_MasterTransformBuffer[instanceId + (uint)TS_Zone_AssetMeshRendererOffset];
                float3 worldPos = m.Col0.xyz * vertex.x + m.Col1.xyz * vertex.y + m.Col2.xyz * vertex.z + m.Col3.xyz;
                BoardInput result;
                result.position = mul(UNITY_MATRIX_VP, float4(worldPos, 1.0));
                result.fromLight = worldPos - _WorldSpaceCameraPos;
                return result;
            }

            float4 BoardDepth(BoardInput input) : SV_Target
            {
                float d2 = dot(input.fromLight, input.fromLight);
                return float4(d2, 0.0, 0.0, 0.0);
            }
            ENDCG
        }
    }
    Fallback Off
}
