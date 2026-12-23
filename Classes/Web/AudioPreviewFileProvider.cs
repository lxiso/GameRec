using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.FileProviders.Physical;
using Microsoft.Extensions.Primitives;
using RePlays.Editing;
using System;
using System.IO;

namespace RePlays.Web {
    // the audio previews, for the static file middleware (which does the Range, so that the player can seek). A request names a
    // preview by its id: /<id>.m4a. The file comes from the service through the id, never from the address: what is not the id
    // of a preview that is ready is not found, and so is a name with a second segment, a dot or a separator
    public sealed class AudioPreviewFileProvider : IFileProvider {
        readonly Func<AudioPreviewService> service;

        // a function, so that nothing is started before the first request that needs it
        public AudioPreviewFileProvider(Func<AudioPreviewService> service) {
            this.service = service;
        }

        public IFileInfo GetFileInfo(string subpath) {
            try {
                if (!AudioPreviewNames.TryParseAddress(subpath, out string id)) return new NotFoundFileInfo(subpath ?? "");
                string full = service()?.ResolveFile(id);
                return full == null ? new NotFoundFileInfo(id) : new PhysicalFileInfo(new FileInfo(full));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) {
                return new NotFoundFileInfo(subpath ?? "");
            }
        }

        public IDirectoryContents GetDirectoryContents(string subpath) => NotFoundDirectoryContents.Singleton;

        public IChangeToken Watch(string filter) => NullChangeToken.Singleton;
    }
}
