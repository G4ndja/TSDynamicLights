using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace TSDynamicLights.Rendering
{
    // Executes cubemap shadow face draws using per-light cached indirect buffers and
    // shared floor/miniature command buffers.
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
            Material material, int rendererIndex, int offset, int faceStride, ComputeBuffer transforms, GraphicsBuffer args)
        {
            properties.SetBuffer(MasterTransforms, transforms);
            for (int face = 0; face < 6; ++face)
            {
                properties.SetInt(MeshOffset, offset + face * faceStride);
                faces[face].DrawMeshInstancedIndirect(mesh, submesh, material, 0, args,
                    (rendererIndex * 6 + face) * GraphicsBuffer.IndirectDrawIndexedArgs.size, properties);
            }
        }

        public void Render(Camera camera, Vector3 eye, float range, RenderTexture target, Mesh floor,
            Material floorMaterial, int faceMask, CommandBuffer[] boardFaces, MiniatureCasters minis,
            LightEntry light, Material miniatureMaterial)
        {
            _floor.Clear();
            if (floor != null)
            {
                _floor.DrawMesh(floor, Matrix4x4.TRS(new Vector3(eye.x, -0.5f, eye.z), Quaternion.identity,
                    new Vector3(range * 4f, 1f, range * 4f)), floorMaterial, 0, 0);
            }

            RecordMiniatures(minis, light, eye, faceMask, miniatureMaterial);

            if (!UsesCamera)
            {
                RenderFacesDirectly(camera, eye, target, faceMask, true, boardFaces);
                return;
            }

            for (int face = 0; face < 6; ++face)
            {
                if ((faceMask & (1 << face)) == 0) continue;
                camera.transform.SetPositionAndRotation(eye, Rotations[face]);
                var pass = boardFaces != null ? boardFaces[face] : null;
                if (pass != null) camera.AddCommandBuffer(CameraEvent.BeforeForwardOpaque, pass);
                try
                {
                    camera.AddCommandBuffer(CameraEvent.BeforeForwardOpaque, _floor);
                    camera.AddCommandBuffer(CameraEvent.BeforeForwardOpaque, _miniatures[face]);
                    try
                    {
                        if (!camera.RenderToCubemap(target, 1 << face))
                            throw new InvalidOperationException("Rendering the shadow cubemap face failed.");
                    }
                    finally
                    {
                        camera.RemoveCommandBuffer(CameraEvent.BeforeForwardOpaque, _miniatures[face]);
                        camera.RemoveCommandBuffer(CameraEvent.BeforeForwardOpaque, _floor);
                    }
                }
                finally { if (pass != null) camera.RemoveCommandBuffer(CameraEvent.BeforeForwardOpaque, pass); }
            }
        }

        public void RefreshMiniatures(Camera camera, RenderTexture target, LightEntry light, Vector3 eye,
            int faceMask, MiniatureCasters minis, Material material)
        {
            if (faceMask == 0) return;
            RecordMiniatures(minis, light, eye, faceMask, material);
            RenderFacesDirectly(camera, eye, target, faceMask, false, null);
        }

        private void RecordMiniatures(MiniatureCasters minis, LightEntry light, Vector3 eye, int faceMask, Material material)
        {
            for (int face = 0; face < _miniatures.Length; ++face)
            {
                if ((faceMask & (1 << face)) == 0) continue;
                var commands = _miniatures[face];
                commands.Clear();
                // Clear the old silhouette even when the new face contains no meshes.
                if (material != null)
                    commands.DrawProcedural(Matrix4x4.identity, material, 1, MeshTopology.Triangles, 3);
            }
            if (material != null) minis?.Record(_miniatures, light, eye, faceMask, material);
        }

        internal static int IntersectingFaces(Bounds bounds, Vector3 eye, int faceMask)
        {
            const float seamPadding = 0.002f;
            Vector3 center = bounds.center - eye;
            Vector3 extents = bounds.extents;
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

        private void RenderFacesDirectly(Camera camera, Vector3 eye, RenderTexture target, int faceMask,
            bool renderBoard, CommandBuffer[] boardFaces)
        {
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
                    Graphics.SetRenderTarget(target, 0, (CubemapFace)face);
                    if (renderBoard) GL.Clear(true, true, camera.backgroundColor);

                    var view = Matrix4x4.identity;
                    view.SetRow(0, ViewRow(Right[face], eye));
                    view.SetRow(1, ViewRow(Up[face], eye));
                    view.SetRow(2, ViewRow(Back[face], eye));
                    GL.modelview = view;
                    GL.LoadProjectionMatrix(projection);
                    if (renderBoard)
                    {
                        if (boardFaces != null) Graphics.ExecuteCommandBuffer(boardFaces[face]);
                        Graphics.ExecuteCommandBuffer(_floor);
                    }
                    Graphics.ExecuteCommandBuffer(_miniatures[face]);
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
