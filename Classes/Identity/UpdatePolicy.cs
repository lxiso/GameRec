namespace RePlays.Identity {
    public enum UpdateAction { Nothing, Tell, Install }

    // what to do when there is a version newer than the installed one
    public static class UpdatePolicy {
        // the setting is written by the interface: "automatic", "manual" or "off" ("none" in old settings).
        // the button that updates now is an order, whatever the setting is
        public static UpdateAction ForNewVersion(string setting, bool asked) {
            if (asked) return UpdateAction.Install;
            return setting switch {
                "automatic" => UpdateAction.Install,
                "off" or "none" => UpdateAction.Nothing,
                _ => UpdateAction.Tell,
            };
        }
    }
}
