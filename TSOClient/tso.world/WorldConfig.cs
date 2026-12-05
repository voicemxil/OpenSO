using FSO.Common;
using FSO.LotView.Model;

namespace FSO.LotView
{
    public class WorldConfig
    {
        public static WorldConfig Current = new WorldConfig();

        //(off, advanced, +3d wall, ultra)
        public int LightingMode;

        public bool AdvancedLighting
        {
            get
            {
                return (LightingMode > 0);
            }
        }
        public bool Shadow3D
        {
            get
            {
                return (LightingMode > 1);
            }
        }
        public bool UltraLighting
        {
            get
            {
                return (LightingMode > 2);
            }
        }
        public bool Weather = true;
        public int SurroundingLots = 0;
        public bool SmoothZoom
        {
            get
            {
                return _EnableTransitions;
            }
            set
            {

            }
        }
        public int AA = 0; //legacy AA preset (unused by ChangeAAMode now; kept for compatibility)

        // Decoupled anti-aliasing pipeline (see World.ChangeAAMode).
        public int MSAA = 0;            //hardware MSAA samples: 0/2/4/8
        public int SuperSampling = 1;   //legacy supersample factor: 1 (off) or 2; superseded by RenderScale
        public float RenderScale = 1f;  //render scale: <1 upscale (FSR/EASU), 1 native, >1 supersample
        public float OutputScale = 1f;  //temporal AA output as a fraction of the window (<= 1); the post chain runs there, then a spatial upscale
        public int PostAA = 0;          //0=Off, 1=FXAA, 2=SMAA-Low, 3=SMAA-High (post-process shader pass)
        public int Sharpen = 0;         //0=Bilinear, 1=FSR (EASU+RCAS) resolve
        public float SharpenAmount = 0.25f;

        // Temporal / motion effects. TAA + per-pixel motion blur are 3D-mode-only (need a velocity buffer);
        // MotionBlur=1 is a 2D camera-derived blur during smooth zoom/pan, no velocity needed.
        public bool TAA = false;
        public bool TAALite = false;        //with TAA on: run the lighter "Cosmic TAA Lite" resolve technique
        public int MotionBlur = 0;          //0=Off, 1=Camera (2D), 2=PerPixel (3D)
        public float MotionBlurAmount = 0.15f; // matches the GlobalSettings default ("3" on the 0-10 slider)
        public bool Bloom = false;          //threshold bright-pass bloom (post-process)
        public float BloomThreshold = 1.0f; //luminance bright-pass threshold (0..2, LDR so >1 means only specular/sky highlights bloom)
        public float BloomIntensity = 0.5f; //composite strength (0..1, shader scales internally)
        public bool AO = false;             //SSAO ambient occlusion (3D only)
        public float AORadius = 0.5f;       //world-space sample radius
        public float AOIntensity = 1.0f;    //AO multiplier in the composite (0..2)
        public bool VelocityDebug = false;  //diagnostic: visualize MRT1 velocity buffer to screen (3D only)
        public bool VelocityDebugDepth = false; //diagnostic: velocity debug shows packed DEPTH (v.b) instead of hue
        public bool TAADebug = false;       //diagnostic: TAA meta/trust debug view (TAA dropdown "On + Debug")
        public int Upscaler = 0;            //spatial upscaler (to the window): 0 = FSR 1 (EASU), 2 = sharp bilinear. Temporal upscaling is part of TAA now.

        public bool Directional = true;
        public bool Complex = false;

        // GPU instancing for repeated identical lot objects (same DGRP mesh + same dynamic-sprite
        // state). Off switches back to the per-object draw path with no other behavior change - keep
        // this available as an escape hatch if an instancing artifact ever surfaces.
        public bool ObjectInstancing = true;

        private bool _EnableTransitions = false;
        public bool EnableTransitions
        {
            get
            {
                return _EnableTransitions;
            }
            set
            {
                _EnableTransitions = FSOEnvironment.Enable3D && value;
            }
        }

        public GlobalGraphicsMode Mode = GlobalGraphicsMode.Hybrid2D;

        public int PassOffset
        {
            get {
                return (AdvancedLighting)?1:0;
            }
        }

        public int DirPassOffset
        {
            get
            {
                return (AdvancedLighting) ? ((Directional)?1:1) : 0;
            }
        }
    }
}
