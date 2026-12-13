using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace TSDynamicLights.Rendering
{
    // Executes cubemap shadow face draws into single-channel R32_SFloat targets with shared 2D depth
    // on Direct3D 11 and lazy face-masked miniature cubemap updates.
    internal sealed class CubemapFaceCommands : IDisposable
    {
        private static readonly int MasterTransforms = Shader.PropertyToID("TS_Zone_MasterTransformBuffer");
        private static readonly int CameraPosition = Shader.PropertyToID("_WorldSpaceCameraPos");
        private static readonly int MeshOffset = Shader.PropertyToID("TS_Zone_AssetMeshRendererOffset");
        // View-space row axes in Unity cubemap-face order.
        private static readonly Vector3[] Right = {
            Vector3.back, Vector3.forward, Vector3.right, Vector3.right, Vector3.right, Vector3.left
        };
        private static readonly Vector3[] Up = {
            Vector3.down, Vector3.down, Vector3.forward, Vector3.back, Vector3.down, Vector3.down
        };
        private static readonly Vector3[] Back = {
            Vector3.left, Vector3.right, Vector3.down, Vector3.up, Vector3.back, Vector3.forward
        };
        private static readonly Quaternion[] Rotations = {
            Quaternion.Euler(0, 90, 0), Quaternion.Euler(0, -90, 0),
            Quaternion.Euler(-90, 0, 0), Quaternion.Euler(90, 0, 0),
            Quaternion.identity, Quaternion.Euler(0, -180, 0)
        };
        private readonly CommandBuffer _floor = new CommandBuffer { name = "Dynamic lights floor" };
        private readonly CommandBuffer[] _miniatures = new CommandBuffer[6];

        public bool UsesCamera { get; } = SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11;

        public CubemapFaceCommands()
        {
            for (int i = 0; i < _miniatures.Length; ++i)
                _miniatures[i] = new CommandBuffer { name = "Dynamic lights miniature face " + i };
        }

        public static void AddMesh(CommandBuffer[] faces, MaterialPropertyBlock properties, Mesh mesh, int submesh,
            Material material, int shaderPass, int rendererIndex, int offset, int faceStride, ComputeBuffer transforms, GraphicsBuffer args)
        {
            properties.Clear();
            properties.SetBuffer(MasterTransforms, transforms);
            for (int face = 0; face < 6; ++face)
            {
                properties.SetInt(MeshOffset, offset + face * faceStride);
                faces[face].DrawMeshInstancedIndirect(mesh, submesh, material, shaderPass, args,
                    (rendererIndex * 6 + face) * GraphicsBuffer.IndirectDrawIndexedArgs.size, properties);
            }
        }

        public int Render(Camera camera, Vector3 eye, float range, RenderTexture boardTarget,
            RenderTexture boardDepth, Mesh floor, Material floorMaterial, int floorPass, int faceMask,
            CommandBuffer[] boardFaces, MiniatureCasters minis, LightEntry light, Material miniatureMaterial,
            Func<RenderTexture> ensureMiniatureTarget, Func<int, RenderTexture> getDepthForSize)
        {
            if (faceMask == 0) return 0;

            _floor.Clear();
            bool hasFloor = floor != null;
            int floorFaceMask = 63;
            if (hasFloor)
            {
                // The synthetic floor slab occupies y in [-1, 0]. It cannot project onto +Y when eye.y > 0.05
                // or onto -Y when eye.y < -1.05.
                if (eye.y > 0.05f) floorFaceMask &= ~(1 << 2);
                else if (eye.y < -1.05f) floorFaceMask &= ~(1 << 3);

                _floor.DrawMesh(floor, Matrix4x4.TRS(new Vector3(eye.x, -0.5f, eye.z), Quaternion.identity,
                    new Vector3(range * 4f, 1f, range * 4f)), floorMaterial, 0, floorPass);
            }

            if (!UsesCamera)
            {
                RenderBoardFacesDirectly(camera, eye, boardTarget, boardDepth, faceMask, floorFaceMask, hasFloor, boardFaces);
            }
            else
            {
                for (int face = 0; face < 6; ++face)
                {
                    int bit = 1 << face;
                    if ((faceMask & bit) == 0) continue;
                    camera.transform.SetPositionAndRotation(eye, Rotations[face]);
                    var pass = boardFaces != null ? boardFaces[face] : null;
                    bool drawFloor = hasFloor && (floorFaceMask & bit) != 0;
                    if (pass != null) camera.AddCommandBuffer(CameraEvent.BeforeForwardOpaque, pass);
                    try
                    {
                        if (drawFloor) camera.AddCommandBuffer(CameraEvent.BeforeForwardOpaque, _floor);
                        try
                        {
                            if (!camera.RenderToCubemap(boardTarget, bit))
                                throw new InvalidOperationException("Rendering the shadow cubemap face failed.");
                        }
                        finally
                        {
                            if (drawFloor) camera.RemoveCommandBuffer(CameraEvent.BeforeForwardOpaque, _floor);
                        }
                    }
                    finally { if (pass != null) camera.RemoveCommandBuffer(CameraEvent.BeforeForwardOpaque, pass); }
                }
            }

            return RefreshMiniatures(camera, light, eye, faceMask, minis, miniatureMaterial,
                ensureMiniatureTarget, getDepthForSize);
        }

        public int RefreshMiniatures(Camera camera, LightEntry light, Vector3 eye, int faceMask,
            MiniatureCasters minis, Material material, Func<RenderTexture> ensureMiniatureTarget,
            Func<int, RenderTexture> getDepthForSize)
        {
            if (faceMask == 0 || minis == null || material == null) return 0;
            for (int face = 0; face < _miniatures.Length; ++face)
                if ((faceMask & (1 << face)) != 0)
                    _miniatures[face].Clear();

            int populatedFaces = minis.Record(_miniatures, light, eye, faceMask, material);
            if (populatedFaces == 0) return 0;

            RenderTexture miniTarget = ensureMiniatureTarget?.Invoke();
            if (miniTarget == null) return 0;

            if (!UsesCamera)
            {
                RenderTexture miniDepth = getDepthForSize?.Invoke(miniTarget.width);
                RenderMiniatureFacesDirectly(camera, eye, miniTarget, miniDepth, populatedFaces);
            }
            else
            {
                for (int face = 0; face < 6; ++face)
                {
                    int bit = 1 << face;
                    if ((populatedFaces & bit) == 0) continue;
                    camera.transform.SetPositionAndRotation(eye, Rotations[face]);
                    camera.AddCommandBuffer(CameraEvent.BeforeForwardOpaque, _miniatures[face]);
                    try
                    {
                        if (!camera.RenderToCubemap(miniTarget, bit))
                            throw new InvalidOperationException("Rendering the miniature shadow face failed.");
                    }
                    finally
                    {
                        camera.RemoveCommandBuffer(CameraEvent.BeforeForwardOpaque, _miniatures[face]);
                    }
                }
            }
            return populatedFaces;
        }

        internal static int IntersectingFaces(Bounds bounds, Vector3 eye, int faceMask)
        {
            // Scale seam padding with distance (~1 texel on 512 miniature cube) so 2x2 Gather taps
            // near face borders always find adjacent miniature faces even on distant lights.
            Vector3 center = bounds.center - eye;
            Vector3 extents = bounds.extents;
            float maxCoord = Mathf.Max(
                Mathf.Abs(center.x) + extents.x,
                Mathf.Max(Mathf.Abs(center.y) + extents.y, Mathf.Abs(center.z) + extents.z));
            float seamPadding = Mathf.Max(0.015f, maxCoord * (2f / 512f));
            Vector3 nearest = new Vector3(
                Mathf.Max(0f, Mathf.Abs(center.x) - extents.x),
                Mathf.Max(0f, Mathf.Abs(center.y) - extents.y),
                Mathf.Max(0f, Mathf.Abs(center.z) - extents.z));

            float x = Mathf.Max(nearest.y, nearest.z) - extents.x - seamPadding;
            float y = Mathf.Max(nearest.x, nearest.z) - extents.y - seamPadding;
            float z = Mathf.Max(nearest.x, nearest.y) - extents.z - seamPadding;
            int intersecting = 0;
            if (center.x >= x) intersecting |= 1 << 0;
            if (-center.x >= x) intersecting |= 1 << 1;
            if (center.y >= y) intersecting |= 1 << 2;
            if (-center.y >= y) intersecting |= 1 << 3;
            if (center.z >= z) intersecting |= 1 << 4;
            if (-center.z >= z) intersecting |= 1 << 5;
            return intersecting & faceMask;
        }

        private void RenderBoardFacesDirectly(Camera camera, Vector3 eye, RenderTexture target,
            RenderTexture scratch, int faceMask, int floorFaceMask, bool hasFloor, CommandBuffer[] boardFaces)
        {
            RenderTexture renderDest = scratch != null ? scratch : target;
            var projection = Matrix4x4.Perspective(90f, 1f, camera.nearClipPlane, camera.farClipPlane);
            var previousTarget = RenderTexture.active;
            var previousPosition = Shader.GetGlobalVector(CameraPosition);
            bool previousCulling = GL.invertCulling;
            GL.PushMatrix();
            try
            {
                GL.invertCulling = true;
                Shader.SetGlobalVector(CameraPosition, eye);
                for (int face = 0; face < 6; ++face)
                {
                    int bit = 1 << face;
                    if ((faceMask & bit) == 0) continue;
                    if (renderDest.dimension == TextureDimension.Tex2D) Graphics.SetRenderTarget(renderDest);
                    else Graphics.SetRenderTarget(renderDest, 0, (CubemapFace)face);
                    GL.Clear(true, true, camera.backgroundColor);

                    var view = Matrix4x4.identity;
                    view.SetRow(0, ViewRow(Right[face], eye));
                    view.SetRow(1, ViewRow(Up[face], eye));
                    view.SetRow(2, ViewRow(Back[face], eye));
                    GL.modelview = view;
                    GL.LoadProjectionMatrix(projection);
                    if (boardFaces != null) Graphics.ExecuteCommandBuffer(boardFaces[face]);
                    if (hasFloor && (floorFaceMask & bit) != 0) Graphics.ExecuteCommandBuffer(_floor);
                    if (scratch != null && !ReferenceEquals(scratch, target))
                        Graphics.CopyTexture(scratch, scratch.dimension == TextureDimension.Tex2D ? 0 : face, 0, target, face, 0);
                }
            }
            finally
            {
                GL.invertCulling = previousCulling;
                GL.PopMatrix();
                RenderTexture.active = previousTarget;
                Shader.SetGlobalVector(CameraPosition, previousPosition);
            }
        }

        private void RenderMiniatureFacesDirectly(Camera camera, Vector3 eye, RenderTexture target,
            RenderTexture scratch, int faceMask)
        {
            RenderTexture renderDest = scratch != null ? scratch : target;
            var projection = Matrix4x4.Perspective(90f, 1f, camera.nearClipPlane, camera.farClipPlane);
            var previousTarget = RenderTexture.active;
            var previousPosition = Shader.GetGlobalVector(CameraPosition);
            bool previousCulling = GL.invertCulling;
            GL.PushMatrix();
            try
            {
                GL.invertCulling = true;
                Shader.SetGlobalVector(CameraPosition, eye);
                for (int face = 0; face < 6; ++face)
                {
                    if ((faceMask & (1 << face)) == 0) continue;
                    if (renderDest.dimension == TextureDimension.Tex2D) Graphics.SetRenderTarget(renderDest);
                    else Graphics.SetRenderTarget(renderDest, 0, (CubemapFace)face);
                    GL.Clear(true, true, camera.backgroundColor);

                    var view = Matrix4x4.identity;
                    view.SetRow(0, ViewRow(Right[face], eye));
                    view.SetRow(1, ViewRow(Up[face], eye));
                    view.SetRow(2, ViewRow(Back[face], eye));
                    GL.modelview = view;
                    GL.LoadProjectionMatrix(projection);
                    Graphics.ExecuteCommandBuffer(_miniatures[face]);
                    if (scratch != null && !ReferenceEquals(scratch, target))
                        Graphics.CopyTexture(scratch, scratch.dimension == TextureDimension.Tex2D ? 0 : face, 0, target, face, 0);
                }
            }
            finally
            {
                GL.invertCulling = previousCulling;
                GL.PopMatrix();
                RenderTexture.active = previousTarget;
                Shader.SetGlobalVector(CameraPosition, previousPosition);
            }
        }

        private static Vector4 ViewRow(Vector3 axis, Vector3 eye) =>
            new Vector4(axis.x, axis.y, axis.z, -Vector3.Dot(axis, eye));

        public void Dispose()
        {
            _floor.Release();
            foreach (var buffer in _miniatures) buffer.Release();
        }
    }
}
