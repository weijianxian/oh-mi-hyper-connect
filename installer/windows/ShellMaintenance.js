// Windows Installer type 5 actions. Only the execute sequence can set these private properties.
function FindPreviousApplication() {
    try {
        var installer = Session.Installer;
        var oldProduct = Session.Property("WIX_UPGRADE_DETECTED");
        var related = installer.RelatedProducts(Session.Property("UpgradeCode"));
        if (related.Count != 1 || related.Item(0) != oldProduct || installer.ProductState(oldProduct) != 5)
            return 1;

        // The Application component's file key and auto-generated GUID are stable across releases.
        var view = Session.Database.OpenView(
            "SELECT `ComponentId` FROM `Component` WHERE `Component`='Application' AND `KeyPath`='ApplicationExe'");
        view.Execute();
        var row = view.Fetch();
        view.Close();
        if (!row) return 1;
        var component = row.StringData(1);
        var clients = installer.ComponentClients(component);
        if (clients.Count != 1 || clients.Item(0) != oldProduct) return 1;

        var path = installer.ComponentPath(oldProduct, component);
        if (!/^[a-z]:\\(?:[^\\]+\\)*OhMyHyperConnect\.exe$/i.test(path)) return 1;
        var parts = path.split("\\");
        var directory = parts[0] + "\\";
        var directoryFlag = 16, reparseFlag = 1024;
        for (var i = 1; i < parts.length - 1; ++i) {
            directory += parts[i];
            if ((installer.FileAttributes(directory) & (directoryFlag | reparseFlag)) != directoryFlag)
                return 1;
            directory += "\\";
        }
        if (installer.FileAttributes(path) & (directoryFlag | reparseFlag)) return 1;
        Session.Property("ApplicationComponent") = component;
        Session.Property("PreviousApplication") = path;
    } catch (ignored) {
        // Missing or ambiguous registrations leave the user's entries alone.
    }
    return 1;
}

function PrepareMenuUndo() {
    // Correlate this uninstall and its rollback, including repeated installs of the same package.
    var id = "";
    for (var i = 0; i < 4; ++i) {
        id += ("00000000" + Math.floor(Math.random() * 4294967296).toString(16)).slice(-8);
    }
    Session.Property("ForgetMenuUndo") = id;
    return 1;
}

function ForgetMenuUndo() {
    var id = Session.Property("CustomActionData");
    if (/^[0-9a-f]{32}$/.test(id)) {
        try {
            new ActiveXObject("WScript.Shell").RegDelete("HKCU\\Software\\OhMyHyperConnect.MenuUndo\\" + id);
        } catch (ignored) {
            // No marker was created if this installation did not own the menu.
        }
    }
    return 1;
}
