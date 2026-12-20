using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.FileProviders;
using RePlays.Library;
using System;

namespace RePlays.Web {
    // what is served under /media/<token>/: the library's files outside the recordings folder (under .ext/, by media id),
    // then the recordings folder. The gate has already asked for the token and the host. What is not found under .ext/ goes on
    // to the recordings folder like any other address, where it is found only if a folder of that name is really there
    public static class MediaPipeline {
        public static void UseLibraryMedia(IApplicationBuilder app, LocalAccessGate gate, Func<ExternalMediaResolver> external, IFileProvider playsFolder) {
            app.UseStaticFiles(new StaticFileOptions {
                ServeUnknownFileTypes = true,
                RequestPath = gate.MediaRequestPath + "/" + ExternalMediaPaths.Prefix,
                FileProvider = new ExternalMediaFileProvider(external),
            });
            app.UseStaticFiles(new StaticFileOptions {
                ServeUnknownFileTypes = true,
                RequestPath = gate.MediaRequestPath,
                FileProvider = playsFolder,
            });
        }
    }
}
