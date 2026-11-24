using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace TSDynamicLights.Rendering
{
    // The instance offsets and mesh list usually stay the same while the eye moves inside a zone.
    // The commands keep references to the buffers. Their counts and transforms are filled anew on GPU.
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
        private readonly CommandBuffer[] _faces = new CommandBuffer[6];
        private readonly CommandBuffer _floor = new CommandBuffer { name = "Dynamic lights floor" };
        private readonly CommandBuffer _miniatures = new CommandBuffer { name = "Dynamic lights miniature depths" };
        private readonly MaterialPropertyBlock _properties = new MaterialPropertyBlock();

        public bool UsesCamera { get; } = SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11;

        public CubemapFaceCommands()
        {
            for (int i = 0; i < _faces.Length; ++i)
                _faces[i] = new CommandBuffer { name = "Dynamic lights face " + i };
        }

        public void Clear()
        {
            foreach (var face in _faces) face.Clear();
        }

        public void AddMesh(Mesh mesh, int submesh, Material material, int rendererIndex, int offset,
            int faceStride, ComputeBuffer transforms, GraphicsBuffer args)
        {
            _properties.SetBuffer(MasterTransforms, transforms);
            for (int face = 0; face < 6; ++face)
            {
                _properties.SetInt(MeshOffset, offset + face * faceStride);
                _faces[face].DrawMeshInstancedIndirect(mesh, submesh, material, 0, args,
                    (rendererIndex * 6 + face) * GraphicsBuffer.IndirectDrawIndexedArgs.size, _properties);
            }
        }

        public void Render(Camera camera, Vector3 eye, float range, RenderTexture target, Mesh floor,
            Material floorMaterial, int faceMask, bool hasGeometry, MiniatureCasters minis,
            LightEntry light, Material miniatureMaterial)
        {
            _floor.Clear();
            if (floor != null)
            {
                _floor.DrawMesh(floor, Matrix4x4.TRS(new Vector3(eye.x, -0.5f, eye.z), Quaternion.identity,
                    new Vector3(range * 4f, 1f, range * 4f)), floorMaterial, 0, 0);
            }

            RecordMiniatures(minis, light, eye, miniatureMaterial);

            if (!UsesCamera)
            {
                RenderFacesDirectly(camera, eye, target, faceMask, true, hasGeometry);
                return;
            }

            for (int face = 0; face < 6; ++face)
            {
                if ((faceMask & (1 << face)) == 0) continue;
                camera.transform.SetPositionAndRotation(eye, Rotations[face]);
                var pass = hasGeometry ? _faces[face] : null;
                if (pass != null) camera.AddCommandBuffer(CameraEvent.BeforeForwardOpaque, pass);
                try
                {
                    camera.AddCommandBuffer(CameraEvent.BeforeForwardOpaque, _floor);
                    camera.AddCommandBuffer(CameraEvent.BeforeForwardOpaque, _miniatures);
                    try
                    {
                        if (!camera.RenderToCubemap(target, 1 << face))
                            throw new InvalidOperationException("Rendering the shadow cubemap face failed.");
                    }
                    finally
                    {
                        camera.RemoveCommandBuffer(CameraEvent.BeforeForwardOpaque, _miniatures);
                        camera.RemoveCommandBuffer(CameraEvent.BeforeForwardOpaque, _floor);
                    }
                }
                finally { if (pass != null) camera.RemoveCommandBuffer(CameraEvent.BeforeForwardOpaque, pass); }
            }
        }

        public void RefreshMiniatures(Camera camera, RenderTexture target, LightEntry light, Vector3 eye,
            MiniatureCasters minis, Material material)
        {
            RecordMiniatures(minis, light, eye, material);
            RenderFacesDirectly(camera, eye, target, LightVolume.ShadowFaces(light), false, false);
        }

        private void RecordMiniatures(MiniatureCasters minis, LightEntry light, Vector3 eye, Material material)
        {
            _miniatures.Clear();
            if (material == null) return;
            _miniatures.DrawProcedural(Matrix4x4.identity, material, 1, MeshTopology.Triangles, 3);
            minis?.Record(_miniatures, light, eye, material);
        }

        // Match the built-in cubemap camera's exact face basis. Approximating the 90-degree
        // rotations with quaternions can shift depth comparisons along overlapping triangles.
        private void RenderFacesDirectly(Camera camera, Vector3 eye, RenderTexture target, int faceMask,
            bool renderBoard, bool hasGeometry)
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
                        if (hasGeometry) Graphics.ExecuteCommandBuffer(_faces[face]);
                        Graphics.ExecuteCommandBuffer(_floor);
                    }
                    Graphics.ExecuteCommandBuffer(_miniatures);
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
            foreach (var face in _faces) face.Release();
            _floor.Release();
            _miniatures.Release();
        }
    }
}
