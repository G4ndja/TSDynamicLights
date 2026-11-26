Shader "Hidden/TSDynamicLights/Deferred"
{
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
            samplerCUBE _DLShadowMap;
            float4x4 _DLInvProj;
            float4x4 _DLCameraToWorld;
            float4 _DLRect;
            float4 _DLPositionRange;
            float4 _DLDirectionCone;
            float4 _DLColor;
            float4 _DLShadow; // mode, inverse resolution, emitter radius, distance fade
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
                float4 view = mul(_DLInvProj, float4(ndc, depth, 1.0));
                return mul(_DLCameraToWorld, float4(view.xyz / view.w, 1.0)).xyz;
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

            // 12-tap Golden-Angle Vogel disk (xy) with pre-normalized Gaussian weights (z, sum == 1.0).
            static const float3 Vogel12[12] = {
                float3( 0.2041,  0.0000, 0.16424),
                float3(-0.2607,  0.2388, 0.14195),
                float3( 0.0399, -0.4547, 0.12269),
                float3( 0.3282,  0.4280, 0.10604),
                float3(-0.6030, -0.1068, 0.09165),
                float3( 0.5712, -0.3634, 0.07921),
                float3(-0.1911,  0.7107, 0.06847),
                float3(-0.3642, -0.7017, 0.05917),
                float3( 0.7906,  0.2887, 0.05114),
                float3(-0.8224,  0.3395, 0.04420),
                float3( 0.3965, -0.8472, 0.03821),
                float3( 0.2930,  0.9341, 0.03303)
            };

            float RawDepth(float3 direction, float miniatureCasting)
            {
                float2 depths = texCUBElod(_DLShadowMap, float4(direction, 0)).rg;
                return min(depths.r, 8192.0 - depths.g * miniatureCasting);
            }

            float ReceiverDistance(float3 ray, float3 centralRay, float3 normal, float depth, float cosine,
                float angularStep)
            {
                // Project onto the receiver tangent plane, bounded by the known angular step
                // so normal-mapped bumps and grazing rays never warp depth.
                float hitCos = dot(normal, -ray);
                float rawScale = cosine / max(0.001, hitCos);
                float maxDelta = min(0.14, 2.2 * angularStep + 0.004);
                return depth * clamp(rawScale, 1.0 - maxDelta * 1.5, 1.0 + maxDelta);
            }

            // Fast 2x2 cube-face bilinear PCF: evaluates reference depth once for the tap and
            // feeds unnormalized cube-face vectors directly into scale-invariant texCUBElod.
            float BilinearTapVisibility(float3 direction, float refSq, float miniatureCasting, float texel)
            {
                float3 a = abs(direction);
                float3 u, v;
                if (a.x >= a.y && a.x >= a.z)
                {
                    u = float3(0, 0, 1);
                    v = float3(0, 1, 0);
                }
                else if (a.y >= a.z)
                {
                    u = float3(1, 0, 0);
                    v = float3(0, 0, 1);
                }
                else
                {
                    u = float3(1, 0, 0);
                    v = float3(0, 1, 0);
                }

                float3 face = direction / max(a.x, max(a.y, a.z));
                float2 uv = float2(dot(face, u), dot(face, v));
                float2 weight = frac((uv + 1.0) / texel - 0.5);
                float3 tap = face - texel * (weight.x * u + weight.y * v);
                u *= texel;
                v *= texel;
                float c00 = step(refSq, RawDepth(tap, miniatureCasting));
                float c10 = step(refSq, RawDepth(tap + u, miniatureCasting));
                float c01 = step(refSq, RawDepth(tap + v, miniatureCasting));
                float c11 = step(refSq, RawDepth(tap + u + v, miniatureCasting));
                return lerp(lerp(c00, c10, weight.x), lerp(c01, c11, weight.x), weight.y);
            }

            float Visibility(float3 direction, float depth, float3 normal, float cosine, float miniatureCasting)
            {
                [branch] if (_DLShadow.x < 0.5)
                    return 1.0;
                float texel = 2.0 * _DLShadow.y;
                float bias = 0.02 + min(0.10, depth * texel) * (1.0 - cosine);
                float threshold = max(0.0, depth - bias);
                [branch] if (_DLShadow.x < 1.5)
                    return step(threshold * threshold, RawDepth(direction, miniatureCasting));

                float3 up = abs(direction.y) < 0.95 ? float3(0, 1, 0) : float3(1, 0, 0);
                float3 tangent = normalize(cross(up, direction));
                float3 bitangent = cross(direction, tangent);

                float minRadius = 1.72 * texel;
                float maxRadius = 8.0 * texel;
                float maxSearch = _DLShadow.z * 1.35 * max(0.0, depth - 0.30) / (max(depth, 0.30) * 0.30);
                float search = clamp(maxSearch * 1.12, 2.75 * texel, maxRadius * 1.12);
                float guardRadius = 2.25 * texel;

                float blockers = 0.0;
                float blockerDepth = 0.0;

                {
                    float centerDepth = RawDepth(direction, miniatureCasting);
                    if (centerDepth < threshold * threshold)
                    {
                        blockerDepth += sqrt(max(0.0, centerDepth));
                        blockers += 1.0;
                    }
                }
                [unroll] for (int g = 0; g < 6; ++g)
                {
                    float3 tap = normalize(direction + guardRadius * (HexRing[g].x * tangent + HexRing[g].y * bitangent));
                    float radialDepth = RawDepth(tap, miniatureCasting);
                    float reference = max(0.0, ReceiverDistance(tap, direction, normal, depth, cosine, guardRadius) - bias);
                    if (radialDepth < reference * reference)
                    {
                        blockerDepth += sqrt(max(0.0, radialDepth));
                        blockers += 1.0;
                    }
                }
                [unroll] for (int j = 0; j < 4; ++j)
                {
                    float3 tap = normalize(direction + search * (OuterQuad[j].x * tangent + OuterQuad[j].y * bitangent));
                    float radialDepth = RawDepth(tap, miniatureCasting);
                    float reference = max(0.0, ReceiverDistance(tap, direction, normal, depth, cosine, search) - bias);
                    if (radialDepth < reference * reference)
                    {
                        blockerDepth += sqrt(max(0.0, radialDepth));
                        blockers += 1.0;
                    }
                }

                // ~60% of pixels are fully lit and ~35% are deep inside solid shadow (behind walls/props).
                // Exiting early on BOTH skips the 12x4 filter on ~95% of the screen, running it only
                // along the visible soft shadow edge ribbon.
                [branch] if (blockers == 0.0)
                    return 1.0;
                [branch] if (blockers >= 11.0)
                    return 0.0;

                float blocker = blockerDepth / blockers;
                float penumbraAngle = _DLShadow.z * 1.35 * max(0.0, depth - blocker) / (max(blocker, 0.08) * depth);
                float radius = min(sqrt(minRadius * minRadius + penumbraAngle * penumbraAngle), maxRadius);
                float subTexelBias = bias + depth * texel * (1.0 - cosine) * 0.65;

                float lightSum = 0.0;
                [unroll] for (int k = 0; k < 12; ++k)
                {
                    float3 vogel = Vogel12[k];
                    float stepLen = radius * length(vogel.xy);
                    float3 tap = normalize(direction + radius * (vogel.x * tangent + vogel.y * bitangent));
                    float refDist = max(0.0, ReceiverDistance(tap, direction, normal, depth, cosine, stepLen) - subTexelBias);
                    lightSum += vogel.z * BilinearTapVisibility(tap, refDist * refDist, miniatureCasting, texel);
                }
                return lightSum;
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
                float distance = sqrt(max(1e-6, r2));
                float3 fromLight = offset / distance;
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

                float3 shadowRay = fromLight;
                float shadowDistance = distance;
                float shadowCosine = cosine;
                [branch] if (_DLTorchOffset.w > 0.5)
                {
                    float3 shadowOffset = offset + _DLTorchOffset.xyz;
                    shadowDistance = sqrt(max(1e-6, dot(shadowOffset, shadowOffset)));
                    shadowRay = shadowOffset / shadowDistance;
                    shadowCosine = clamp(dot(surfaceNormal, -shadowRay), 0.001, 1.0);
                }
                // Live miniature surfaces use scene geometry only. Their previous poses can still
                // cast on the board, but cannot intermittently darken an already moved figure.
                float miniatureCasting = 1.0;
                [branch] if (_DLReceiversActive > 0.5 && _DLShadow.x > 0.5)
                    miniatureCasting -= step(0.5, tex2D(_DLMiniatureReceivers, uv).r);
                float shadow = lerp(Visibility(shadowRay, shadowDistance, surfaceNormal, shadowCosine, miniatureCasting),
                    1.0, _DLShadow.w);
                float edge = saturate(1.0 - r2 / maxRange2);
                float falloff = edge * edge / (1.0 + r2 * 0.24);
                float3 diffuse = tex2D(_CameraGBufferTexture0, uv).rgb;
                float4 spec = tex2D(_CameraGBufferTexture1, uv);
                float3 view = normalize(_WorldSpaceCameraPos - world);
                float3 halfVector = normalize(view - fromLight + 1e-5);
                float specular = pow(saturate(dot(surfaceNormal, halfVector)), lerp(8.0, 96.0, spec.a));
                return float4((diffuse + spec.rgb * specular) * _DLColor.rgb *
                    (_DLColor.a * cone * cosine * falloff * shadow), 0);
            }
            ENDCG
        }

        Pass
        {
            Name "CLEAR_MINIATURE_DEPTH"
            ColorMask G
            Blend Off

            CGPROGRAM
            #pragma target 4.5
            #pragma vertex Fullscreen
            #pragma fragment ClearMiniatures

            float4 Fullscreen(uint index : SV_VertexID) : SV_POSITION
            {
                float2 corner = float2((index << 1) & 2, index & 2);
                return float4(corner * 2.0 - 1.0, 0.0, 1.0);
            }

            float4 ClearMiniatures() : SV_Target { return 0; }
            ENDCG
        }

        Pass
        {
            Name "MINIATURE_DEPTH"
            ColorMask G
            Blend One One
            BlendOp Max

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
                return float4(0.0, 8192.0 - dot(input.fromLight, input.fromLight), 0.0, 0.0);
            }
            ENDCG
        }

        Pass
        {
            Name "MINIATURE_RECEIVER"
            ColorMask R
            Blend Off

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
                clip(max(1.0e-7, abs(depth) * 0.0001) - abs(depth - position.z));
                return 1;
            }
            ENDCG
        }
    }
    Fallback Off
}
