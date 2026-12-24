using System;
using System.Collections.Generic;

namespace RePlays.Identity {
    // the texts written on this side of the app, which the locale files of the interface cannot reach:
    // the balloons and the menu of the tray, and the notices the window shows for the application. The English text is the key,
    // so a text or a language that is missing here is shown in English instead of not at all
    public static class Texts {
        // read at every text: the language can change while the app is open
        public static Func<string> Language { get; set; } = () => "en";

        public static string T(string english, params object[] args) {
            string text = english;
            if (english != null && byLanguage.TryGetValue(Language() ?? "en", out var texts) && texts.TryGetValue(english, out var translated)) {
                text = translated;
            }
            return args.Length == 0 ? text : string.Format(text, args);
        }

        // no text may hold a double quote or a backslash: WebMessage puts them in json by hand
        public static IReadOnlyDictionary<string, string> Portuguese { get; } = new Dictionary<string, string> {
            // update
            ["Update"] = "Atualização",
            ["Error"] = "Erro",
            ["Checking for updates"] = "Procurando atualizações",
            ["Downloading update"] = "Baixando a atualização",
            ["ReClutch is up to date ({0})."] = "O ReClutch já está na versão mais recente ({0}).",
            ["This copy was not installed, so it cannot update itself."] = "Esta cópia não foi instalada, por isso não se atualiza sozinha.",
            ["Version {0} is available. Install it in Settings > General."] = "A versão {0} está disponível. Instale em Configurações > Geral.",
            ["The update was downloaded. Click Confirm to restart ReClutch and finish."] = "A atualização foi baixada. Clique em Confirmar para reiniciar o ReClutch e concluir.",
            ["Could not check for updates. Details were written to the logs."] = "Não foi possível procurar atualizações. Os detalhes estão nos logs.",

            // menu of the tray and start screen
            ["Check for updates"] = "Procurar atualizações",
            ["Recent links"] = "Links recentes",
            ["Left click to copy to clipboard. Right click to open URL."] = "Clique para copiar o link. Clique com o botão direito para abrir.",
            ["Exit"] = "Sair",
            ["Loading ReClutch"] = "Abrindo o ReClutch",

            // titles
            ["Clip"] = "Clipe",
            ["Capture"] = "Captura",
            ["Screenshot"] = "Captura de tela",
            ["Not recording"] = "Não está gravando",

            // record shortcut, source and screenshot
            ["{0} is not a game that can be recorded. Switch to the game and press the shortcut again."] = "{0} não é um jogo que possa ser gravado. Vá para o jogo e aperte o atalho de novo.",
            ["This program is not a game that can be recorded. Switch to the game and press the shortcut again."] = "Este programa não é um jogo que possa ser gravado. Vá para o jogo e aperte o atalho de novo.",
            ["There is no other game to switch to"] = "Não há outro jogo para onde mudar",
            ["The new source did not respond, the capture stays where it was"] = "A nova fonte não respondeu, a captura continua onde estava",
            ["A screenshot needs a recording or the replay buffer running"] = "A captura de tela precisa de uma gravação ou do replay buffer em andamento",
            ["The screenshot could not be taken, no frame came in time"] = "Não foi possível tirar a captura de tela, nenhuma imagem chegou a tempo",
            ["The screenshot could not be saved"] = "Não foi possível salvar a captura de tela",
            ["Screenshot saved"] = "Captura de tela salva",
            ["Clip shortcuts need a recording with the replay buffer on"] = "Os atalhos de clipe precisam de uma gravação com o replay buffer ligado",
            ["Clip shortcuts of {0} that are off in this recording: {1}. {2}"] = "Atalhos de clipe de {0} desligados nesta gravação: {1}. {2}",
            ["This recording has no replay buffer, they work from the next one."] = "Esta gravação não tem replay buffer, eles funcionam a partir da próxima.",
            ["This recording started without clip shortcuts, they work from the next one."] = "Esta gravação começou sem atalhos de clipe, eles funcionam a partir da próxima.",
            ["They are longer than the buffer of this recording, they work from the next one."] = "São mais longos que o buffer desta gravação, eles funcionam a partir da próxima.",

            // clips and bookmarks
            ["Bookmark not saved, the recording is ending"] = "Marcador não salvo, a gravação está terminando",
            ["A manual bookmark could not be saved, the recording ended before it could be saved"] = "Um marcador manual não pôde ser salvo, a gravação terminou antes",
            ["A manual bookmark could not be saved, its moment is no longer in the replay buffer"] = "Um marcador manual não pôde ser salvo, o momento já saiu do replay buffer",
            ["1 auto highlight event could not be saved, it was older than the replay buffer"] = "1 momento automático não pôde ser salvo, já tinha saído do replay buffer",
            ["{0} auto highlight events could not be saved, they were older than the replay buffer"] = "{0} momentos automáticos não puderam ser salvos, já tinham saído do replay buffer",
            ["Auto clip failed, details were written to the logs"] = "O clipe automático falhou, os detalhes estão nos logs",
            ["Auto clip skipped, not enough recorded yet"] = "Clipe automático ignorado, ainda há pouco gravado",
            ["Clip failed, details were written to the logs"] = "O clipe falhou, os detalhes estão nos logs",
            ["Clip not saved, the recording is ending"] = "Clipe não salvo, a gravação está terminando",
            ["Clip not saved, there is not enough free disk space"] = "Clipe não salvo, falta espaço livre no disco",
            ["Clip not saved: {0}"] = "Clipe não salvo: {0}",
            ["Clip not saved, the file never appeared"] = "Clipe não salvo, o arquivo não apareceu",
            ["Clip not saved, the file was still being written"] = "Clipe não salvo, o arquivo ainda estava sendo gravado",
            ["Clip not saved, the file could not be verified"] = "Clipe não salvo, não foi possível verificar o arquivo",
            ["Clip not verified, the file was still being written and was left in place"] = "Clipe não verificado, o arquivo ainda estava sendo gravado e foi mantido no lugar",
            ["Bookmark clip discarded, its moment is not in the saved replay"] = "Clipe do marcador descartado, o momento não está no replay salvo",
            ["Auto clip discarded: {0}"] = "Clipe automático descartado: {0}",
            ["Auto clip saved with 1 event"] = "Clipe automático salvo com 1 momento",
            ["Auto clip saved with {0} events"] = "Clipe automático salvo com {0} momentos",
            [", shorter than requested ({0})"] = ", mais curto que o pedido ({0})",
            [", {0} more could not be included"] = ", mais {0} não couberam",
            ["the whole buffer"] = "o buffer inteiro",
            ["Clip saved: {0}"] = "Clipe salvo: {0}",
            ["Clip saved: {0}, cut to {1} s because the buffer held less"] = "Clipe salvo: {0}, ficou com {1} s porque o buffer tinha menos",
            ["Clip discarded: {0}, its moment is not in the saved replay"] = "Clipe descartado: {0}, o momento não está no replay salvo",
            ["Clip could not be cut: {0}"] = "Não foi possível cortar o clipe: {0}",
            ["Clip could not be cut: {0}, the full replay was kept"] = "Não foi possível cortar o clipe: {0}, o replay inteiro foi mantido",

            // notices in the window
            ["Warning"] = "Aviso",
            ["Missing obs.dll, recording may not be functional"] = "Falta o arquivo obs.dll, a gravação pode não funcionar",
            ["Success"] = "Pronto",
            ["Settings"] = "Configurações",
            ["Shortcuts"] = "Atalhos",
            ["Upload"] = "Envio",
            ["Downloading"] = "Baixando",
            ["Compressing"] = "Comprimindo",
            ["Creating clip"] = "Criando o clipe",
            ["Recording Error"] = "Erro na gravação",
            ["The recording could not start: {0}"] = "Não foi possível começar a gravação: {0}",
            ["An unexpected error occurred. Details were written to the logs."] = "Ocorreu um erro inesperado. Os detalhes estão nos logs.",
            ["This game could not be captured directly, and display capture is turned off. Turn it on in Settings > Capture to record it."] = "Não foi possível capturar este jogo diretamente, e a captura de monitor está desligada. Ligue em Configurações > Captura para gravar.",
            ["Unable to create folder {0}. Do you have permission to create it?"] = "Não foi possível criar a pasta {0}. Você tem permissão para criá-la?",
            ["Unable to save video"] = "Não foi possível salvar o vídeo",
            ["No space left on drive {0}:. Free up some space by deleting files you do not need."] = "Não há mais espaço no disco {0}:. Libere espaço apagando arquivos de que você não precisa.",
            ["Encoder warning"] = "Codificador",
            ["The previously selected encoder is no longer available. The encoder has been reset to the default option: {0}."] = "O codificador escolhido não está mais disponível. Voltou a ser usado o padrão: {0}.",
            ["Drive Disconnected"] = "Disco desconectado",
            ["The program was unable to access the drive. As a result, the storage location has been reverted to the default location."] = "Não foi possível acessar o disco, por isso as gravações voltaram para a pasta padrão.",
            ["You must have an RTX graphics card to use NVIDIA Noise Removal"] = "A remoção de ruído da NVIDIA precisa de uma placa de vídeo RTX",
            ["Failed to upload clip. More information written to logs."] = "Não foi possível enviar o clipe. Os detalhes estão nos logs.",
            ["Failed to delete video (in use by another process?)"] = "Não foi possível apagar o vídeo. Talvez outro programa esteja usando o arquivo.",
            ["Delete Failed"] = "Não foi possível apagar",
            ["A recording is in progress. Try creating the clip after it ends."] = "Há uma gravação em andamento. Tente criar o clipe quando ela terminar.",
            ["Failed to create clip"] = "Não foi possível criar o clipe",
            ["Successfully created clip"] = "Clipe criado",
            ["Failed to compress the file"] = "Não foi possível comprimir o arquivo",
            ["Compression size"] = "Tamanho do arquivo",
            ["The compressed file turned out to be larger than the original file. We will keep the original file."] = "O arquivo comprimido ficou maior que o original, por isso o original foi mantido.",
            ["Successfully compressed the file from {0} to {1}"] = "Arquivo comprimido de {0} para {1}",
            ["That shortcut is already in use or reserved: {0}"] = "Este atalho já está em uso ou é reservado: {0}",
            ["These shortcuts are already in use or reserved, and were not saved: {0}"] = "Estes atalhos já estão em uso ou são reservados, e não foram salvos: {0}",
            ["Your settings file could not be read. ReClutch is running with default settings and will not overwrite the file until it is restarted."] = "Não foi possível ler o arquivo de configurações. O ReClutch está usando as configurações padrão e não vai alterar o arquivo até ser reiniciado.",
            ["Your settings were not written to disk: the file on disk could not be read and is kept as it is. They apply until ReClutch is closed."] = "As configurações não foram salvas no disco: não foi possível ler o arquivo atual, e ele foi mantido como está. Elas valem até o ReClutch ser fechado.",
            ["Your settings could not be written to disk, the previous file was kept. They apply until ReClutch is closed."] = "Não foi possível salvar as configurações no disco, e o arquivo anterior foi mantido. Elas valem até o ReClutch ser fechado.",
            ["Microsoft Edge WebView2 Runtime is required to run this application."] = "O ReClutch precisa do Microsoft Edge WebView2 Runtime para funcionar.",
            ["Missing Microsoft Edge WebView2 Runtime"] = "Falta o Microsoft Edge WebView2 Runtime",

            // reasons, given by the recorder and by the planner of the clips
            ["the recorder is not running"] = "o gravador não está funcionando",
            ["this recorder has no replay buffer"] = "este gravador não tem replay buffer",
            ["the replay buffer is not running"] = "o replay buffer não está funcionando",
            ["the recording stopped"] = "a gravação parou",
            ["libobs could not save the replay buffer"] = "o libobs não conseguiu salvar o replay buffer",
            ["libobs did not report a new saved file"] = "o libobs não informou um novo arquivo salvo",
            ["unexpected error while saving"] = "erro inesperado ao salvar",
            ["shorter than the minimum clip length"] = "mais curto que a duração mínima",
            ["no event falls inside the saved clip"] = "nenhum momento ficou dentro do clipe salvo",
            ["the buffer held less"] = "o buffer tinha menos",
            ["it was saved early by a bookmark"] = "foi salvo antes por um marcador",
            ["the game was closed"] = "o jogo foi fechado",
            ["the recording was restarted"] = "a gravação foi reiniciada",
            ["the capture moved to another game"] = "a captura mudou de jogo",
            ["it was saved before the end"] = "foi salvo antes do fim",
        };

        private static readonly Dictionary<string, IReadOnlyDictionary<string, string>> byLanguage = new() { ["pt"] = Portuguese };

        // why a clip is shorter than asked for; the code is what the clip keeps in its metadata
        public static string ShortenedReason(string code) => code switch {
            "buffer_short" => T("the buffer held less"),
            "manual_flush" => T("it was saved early by a bookmark"),
            "game_closed" => T("the game was closed"),
            "restart" => T("the recording was restarted"),
            "recording_stopped" => T("the recording stopped"),
            "source_switch" => T("the capture moved to another game"),
            _ => T("it was saved before the end"),
        };
    }
}
