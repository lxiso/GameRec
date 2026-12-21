using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.FileProviders;
using RePlays.Editing;
using RePlays.Library;
using System;

namespace RePlays.Web {
    // what is served under /media/<token>/: the library's files outside the recordings folder (under .ext/, by media id),
    // then the audio previews (under .pv/, by preview id), then the recordings folder. The gate has already asked for the token and the host. What is not found under .ext/ goes on
    // to the recordings folder like any other address, where it is found only if a folder of that name is really there
    public static class MediaPipeline {
        public static void UseLibraryMedia(IApplicationBuilder app, LocalAccessGate gate, Func<ExternalMediaResolver> external, IFileProvider playsFolder, Func<AudioPreviewService> previews = null) {
            app.UseStaticFiles(new StaticFileOptions {
                ServeUnknownFileTypes = true,
                RequestPath = gate.MediaRequestPath + "/" + ExternalMediaPaths.Prefix,
                FileProvider = new ExternalMediaFileProvider(external),
            });
            if (previews != null) {
                app.UseStaticFiles(new StaticFileOptions {
                    ServeUnknownFileTypes = true,
                    RequestPath = gate.MediaRequestPath + "/" + AudioPreviewNames.Prefix,
                    FileProvider = new AudioPreviewFileProvider(previews),
                    // a preview is made for one listening: it is not kept by the browser or a proxy, and it is audio and nothing else
                    OnPrepareResponse = context => {
                        context.Context.Response.Headers["Cache-Control"] = "private, no-store";
                        context.Context.Response.Headers["X-Content-Type-Options"] = "nosniff";
                    },
                });
            }
            // .pv is terminal: what the previews did not serve (no provider, an id that is not ready, a path of another shape, empty
            // segments) is not found, and never goes on to the recordings folder, where a file of that name could have been planted
            string mediaPath = gate.MediaRequestPath;
            app.Use(async (context, next) => {
                if (context.Request.Path.StartsWithSegments(mediaPath, out var rest) && IsPreviewNamespace(rest)) {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
                await next();
            });
            app.UseStaticFiles(new StaticFileOptions {
                ServeUnknownFileTypes = true,
                RequestPath = gate.MediaRequestPath,
                FileProvider = playsFolder,
            });
        }

        // the first non-empty segment after the token, compared the way the static files middleware compares its request path
        static bool IsPreviewNamespace(PathString rest) {
            foreach (string segment in rest.Value.Split('/', StringSplitOptions.RemoveEmptyEntries)) {
                return string.Equals(segment, AudioPreviewNames.Prefix, StringComparison.OrdinalIgnoreCase);
            }
            return false;
        }
    }
}
