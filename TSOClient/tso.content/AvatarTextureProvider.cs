using FSO.Content.Framework;
using FSO.Content.Codecs;
using System.Text.RegularExpressions;
using FSO.Content.Model;

namespace FSO.Content
{
    /// <summary>
    /// Provides access to texture (*.jpg) data in FAR3 archives.
    /// </summary>
    public class AvatarTextureProvider : TSOAvatarContentProvider<ITextureRef>
    {
        public AvatarTextureProvider(Content contentManager) : base(contentManager, new TextureCodec(new uint[0], true), // mips: Sims are minified, and TAA needs stable samples
            new Regex(".*/textures/.*\\.dat"),
            new Regex("Avatar/Textures/.*"))
        {
        }
    }
}
