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
            app.UseStaticFiles(new StaticFileOptions {
                ServeUnknownFileTypes = true,
                RequestPath = gate.MediaRequestPath,
                FileProvider = playsFolder,
            });
        }
    }
}
