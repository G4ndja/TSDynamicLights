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

            static const float2 Disk[12] = {
                float2(0.0, 0.0), float2(-0.42, 0.17), float2(0.29, -0.38),
                float2(0.36, 0.46), float2(-0.24, -0.68), float2(-0.64, -0.36),
                float2(0.81, 0.11), float2(-0.25, 0.79), float2(0.56, -0.73),
                float2(0.36, 0.88), float2(-0.94, 0.08), float2(-0.71, 0.57)
            };

            float RawDepth(float3 direction, float miniatureCasting)
            {
                float2 depths = texCUBElod(_DLShadowMap, float4(direction, 0)).rg;
                return min(depths.r, 8192.0 - depths.g * miniatureCasting);
            }

            float ReceiverDistance(float3 ray, float3 normal, float depth, float cosine)
            {
                // Correct on the tangent plane near the receiver. Clamp when the
                // ray approaches grazing angles to retain real foreground blockers.
                float hitCos = dot(normal, -ray);
                float scale = clamp(cosine / max(0.001, hitCos), 0.86, 1.14);
                return depth * scale;
            }

            float Visibility(float3 direction, float depth, float3 normal, float cosine, float miniatureCasting)
            {
                [branch] if (_DLShadow.x < 0.5)
                    return 1;
                float bias = 0.02 + min(0.10, depth * 2.0 * _DLShadow.y) * (1.0 - cosine);
                float threshold = max(0.0, depth - bias);
                [branch] if (_DLShadow.x < 1.5)
                    return step(threshold * threshold, RawDepth(direction, miniatureCasting));

                float3 up = abs(direction.y) < 0.95 ? float3(0, 1, 0) : float3(1, 0, 0);
                float3 tangent = normalize(cross(up, direction));
                float3 bitangent = cross(direction, tangent);
                float texel = 2.0 * _DLShadow.y;
                float search = clamp(_DLShadow.z / max(depth, 0.5), texel, 4.0 * texel);
                float blockers = 0;
                float blockerDepth = 0;

                [unroll] for (int j = 0; j < 8; ++j)
                {
                    float3 tap = normalize(direction + search * (Disk[j].x * tangent + Disk[j].y * bitangent));
                    float radialDepth = RawDepth(tap, miniatureCasting);
                    float reference = max(0.0, ReceiverDistance(tap, normal, depth, cosine) - bias);
                    if (radialDepth < reference * reference)
                    {
                        blockerDepth += sqrt(max(0, radialDepth));
                        blockers += 1;
                    }
                }
                if (blockers == 0)
                    return 1;

                float blocker = blockerDepth / blockers;
                float penumbra = _DLShadow.z * max(0.0, depth - blocker) / max(blocker, 0.08);
                float radius = clamp(penumbra / depth, texel * 0.65, texel * 7.0);
                float lightSum = 0;
                [unroll] for (int k = 0; k < 12; ++k)
                {
                    float3 tap = normalize(direction + radius * (Disk[k].x * tangent + Disk[k].y * bitangent));
                    float reference = max(0.0, ReceiverDistance(tap, normal, depth, cosine) - bias);
                    lightSum += step(reference * reference, RawDepth(tap, miniatureCasting));
                }
                return lightSum * (1.0 / 12.0);
            }

            float4 LightPixel(FragmentInput input) : SV_Target
            {
                float2 raster = input.ndc * float2(1.0, _ProjectionParams.x);
                float2 uv = raster * 0.5 + 0.5;
                #if UNITY_UV_STARTS_AT_TOP
                    uv.y = 1.0 - uv.y;
                #endif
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
                    shadowCosine = saturate(dot(surfaceNormal, -shadowRay));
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
                float2 uv = position.xy * _DLReceiverSize.xy;
                #if !UNITY_UV_STARTS_AT_TOP
                    uv.y = 1.0 - uv.y;
                #endif
                float depth = SAMPLE_DEPTH_TEXTURE(_CameraDepthTexture, uv);
                clip(max(1.0e-7, abs(depth) * 0.0001) - abs(depth - position.z));
                return 1;
            }
            ENDCG
        }
    }
    Fallback Off
}
