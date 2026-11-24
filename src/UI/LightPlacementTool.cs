using UnityEngine;

namespace TSDynamicLights
{
    public sealed class LightPlacementTool : BoardTool
    {
        internal LightEditor Editor { get; set; }

        protected override void Begin() { }
        protected override void End() => Editor?.OnToolEnded();
        public override bool HandleCameraMovement() => true;
        public override bool IgnoreCameraZoom() => Editor?.MouseOverWindow == true;
        public override bool ShouldRightClickGoBack() => true;
        public override bool IsSuppressingEscape() => true;
        public override void Back() => Editor?.Back();
        public override void OnCameraClick(CameraController.CameraClickEvent click)
        {
            if (click.isClick && click.buttonID == 0 && Editor?.MouseOverWindow == false)
                Editor.BoardClick(click);
        }
    }
}
