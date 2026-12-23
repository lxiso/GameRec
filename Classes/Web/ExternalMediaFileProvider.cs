using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.FileProviders.Physical;
using Microsoft.Extensions.Primitives;
using RePlays.Library;
using System;
using System.IO;

namespace RePlays.Web {
    // the files the library keeps outside the recordings folder, for the static file middleware (which does the Range, so
    // that the video can be sought). A request names a media by its id: /m/<id>/<name> or /t/<id>.jpg. The path comes from
    // the index through the resolver, never from the address, and the name in the address only has to be the name of the
    // file's own type, since the browser takes the type from it
    public sealed class ExternalMediaFileProvider : IFileProvider {
        readonly Func<ExternalMediaResolver> resolver;

        // a function, so that the library is not started before the first request that needs it
        public ExternalMediaFileProvider(Func<ExternalMediaResolver> resolver) {
            this.resolver = resolver;
        }

        public IFileInfo GetFileInfo(string subpath) {
            try {
                var kind = ExternalMediaPaths.Parse(subpath, out string id, out string name);
                if (kind == ExternalMediaPaths.Kind.None) return new NotFoundFileInfo(subpath ?? "");
                var media = resolver();
                if (media == null) return new NotFoundFileInfo(name);
                if (kind == ExternalMediaPaths.Kind.Thumbnail) {
                    string thumb = media.ResolveThumbnail(id);
                    return thumb == null ? new NotFoundFileInfo(name) : new PhysicalFileInfo(new FileInfo(thumb));
                }
                string full = media.ResolveVideo(id);
                // the type the request says is the type of the file: the address cannot make a video be served as a page
                if (full == null || !string.Equals(Path.GetExtension(name), Path.GetExtension(full), StringComparison.OrdinalIgnoreCase)) return new NotFoundFileInfo(name);
                return new PhysicalFileInfo(new FileInfo(full));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) {
                return new NotFoundFileInfo(subpath ?? "");
            }
        }

        public IDirectoryContents GetDirectoryContents(string subpath) => NotFoundDirectoryContents.Singleton;

        public IChangeToken Watch(string filter) => NullChangeToken.Singleton;
    }
}
