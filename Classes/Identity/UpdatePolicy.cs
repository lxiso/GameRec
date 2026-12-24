namespace RePlays.Identity {
    public enum UpdateAction { Nothing, Tell, Install }

    // who asked for the check: nobody (the start of the app), someone who wants to know if there is a new
    // version, or someone who already knows and wants it installed
    public enum UpdateRequest { Background, Look, Install }

    // what to do when there is a version newer than the installed one
    public static class UpdatePolicy {
        // the setting is written by the interface: "automatic", "prompt" or "off" ("none" in old settings).
        // the button that updates now is an order, whatever the setting is, and whoever looks is always answered
        public static UpdateAction ForNewVersion(string setting, UpdateRequest request) {
            if (request == UpdateRequest.Install) return UpdateAction.Install;
            return setting switch {
                "automatic" => UpdateAction.Install,
                "off" or "none" when request == UpdateRequest.Background => UpdateAction.Nothing,
                _ => UpdateAction.Tell,
            };
        }
    }
}
