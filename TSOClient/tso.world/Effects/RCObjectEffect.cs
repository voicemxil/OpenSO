using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace FSO.LotView.Effects
{
    public class RCObjectEffect : LightMappedEffect
    {
        protected override Type TechniqueType
        {
            get { return typeof(RCObjectTechniques); }
        }

        private EffectParameter pWorld;
        private EffectParameter pViewProjection;
        // Velocity (motion vectors) params. Null until the shader is rebuilt with these uniforms — kept
        // null-safe so the existing RCObject.xnb still loads while the shader extension is staged.
        private EffectParameter pPreviousWorld;
        private EffectParameter pPreviousViewProjection;
        private EffectParameter pJitterNDC;
        private EffectParameter pMipBias;

        private EffectParameter pObjectID;
        private EffectParameter pUVScale;
        private EffectParameter pAmbientLight;
        private EffectParameter pSideMask;

        private EffectParameter pMeshTex;
        private EffectParameter pAnisoTex;
        private EffectParameter pMaskTex;

        public Matrix World
        {
            set
            {
                pWorld.SetValue(value);
            }
        }
        public Matrix ViewProjection
        {
            set
            {
                pViewProjection.SetValue(value);
            }
        }

        public Matrix PreviousWorld
        {
            set { if (pPreviousWorld != null) pPreviousWorld.SetValue(value); }
        }
        public Matrix PreviousViewProjection
        {
            set { if (pPreviousViewProjection != null) pPreviousViewProjection.SetValue(value); }
        }
        // Current-frame TAA jitter (NDC) so the velocity pass can subtract it (jitter-free motion vectors).
        public Vector2 JitterNDC
        {
            set { if (pJitterNDC != null) pJitterNDC.SetValue(value); }
        }
        // Negative texture LOD bias under TAA at render scale < 1 — see RCObject.fx MipBias.
        public float MipBias
        {
            set { if (pMipBias != null) pMipBias.SetValue(value); }
        }

        public float ObjectID
        {
            set
            {
                pObjectID.SetValue(value);
            }
        }

        private Vector2 _CurrentUVScale = new Vector2();
        public Vector2 UVScale
        {
            set
            {
                // Avoid redundant updates for this parameter.
                if (value != _CurrentUVScale)
                {
                    _CurrentUVScale = value;
                    pUVScale.SetValue(value);
                }
            }
        }
        public Vector4 AmbientLight
        {
            set
            {
                pAmbientLight.SetValue(value);
            }
        }
        public float SideMask
        {
            set
            {
                pSideMask.SetValue(value);
            }
        }

        public Texture2D MeshTex
        {
            set
            {
                pMeshTex.SetValue(value);
            }
        }
        public Texture2D AnisoTex
        {
            set
            {
                if (pAnisoTex == null) pMeshTex.SetValue(value);
                else pAnisoTex.SetValue(value);
            }
        }
        public Texture2D MaskTex
        {
            set
            {
                pMaskTex.SetValue(value);
            }
        }

        public RCObjectEffect(Effect cloneSource) : base(cloneSource)
        {
        }

        public RCObjectEffect(GraphicsDevice graphicsDevice, byte[] effectCode) : base(graphicsDevice, effectCode)
        {
        }

        public RCObjectEffect(GraphicsDevice graphicsDevice, byte[] effectCode, int index, int count) : base(graphicsDevice, effectCode, index, count)
        {
        }

        protected override void PrepareParams()
        {
            base.PrepareParams();
            pWorld = Parameters["World"];
            pViewProjection = Parameters["ViewProjection"];
            pPreviousWorld = Parameters["PreviousWorld"];                     //null if shader not yet extended
            pPreviousViewProjection = Parameters["PreviousViewProjection"];  //null if shader not yet extended
            pJitterNDC = Parameters["JitterNDC"];                            //null if shader not yet extended
            pMipBias = Parameters["MipBias"];                                //null if shader not yet extended

            pObjectID = Parameters["ObjectID"];
            pUVScale = Parameters["UVScale"];
            pAmbientLight = Parameters["AmbientLight"];
            pSideMask = Parameters["SideMask"];

            pMeshTex = Parameters["MeshTex"];
            pAnisoTex = Parameters["AnisoTex"];
            pMaskTex = Parameters["MaskTex"];
        }

        public void SetTechnique(RCObjectTechniques technique)
        {
            SetTechnique((int)technique);
        }
    }

    public enum RCObjectTechniques
    {
        Draw = 0,
        DepthClear,
        DisabledDraw,
        WallDraw,
        WallLMap,
        LMapDraw,
        DrawWithVelocity, //writes color to MRT0 + screen-space velocity to MRT1 (motion blur / TAA)
        WallDrawWithVelocity, //walls with velocity output for motion blur / TAA
        DrawInstanced, //GPU-instanced variant of Draw - per-instance World read from stream-1 vertex data
        DrawInstancedWithVelocity, //GPU-instanced variant of DrawWithVelocity
        DisabledDrawWithVelocity, //DisabledDraw for use while the velocity targets are bound
        // Velocity + normal only, for the single-sampled prepass (see PPXDepthEngine.BeginPrepass)
        Prepass,
        PrepassInstanced,
        PrepassDisabled,
        PrepassWall,
    }
}
