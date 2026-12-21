"""Linux desktop view. Only the native dialog process reads secret values."""
import base64
import json
import os
import re
import sys
import threading
import gi

gi.require_version("Gtk", "3.0")
from gi.repository import Gio, GLib, Gtk

ORIGIN = "https://credbroker.invalid/"
ENGLISH = os.environ.get("CB_UI_LANGUAGE", "").lower() == "en"


def tr(cs, en):
    return en if ENGLISH else cs


def window_title(english):
    return "CredBroker · " + ("Access management" if english else "Správa přístupů")


def choose(parent):
    picker = Gtk.FileChooserDialog(title=tr("Vyberte soubor", "Select file"), transient_for=parent,
                                   action=Gtk.FileChooserAction.OPEN)
    picker.add_buttons(tr("Zrušit", "Cancel"), Gtk.ResponseType.CANCEL, tr("Vybrat", "Select"), Gtk.ResponseType.OK)
    try:
        return picker.get_filename() if picker.run() == Gtk.ResponseType.OK else None
    finally:
        picker.destroy()


def dialog(req):
    box = Gtk.Dialog(title="CredBroker · " + req["title"])
    box.set_default_size(520, 200)
    box.add_buttons(tr("Zrušit", "Cancel"), Gtk.ResponseType.CANCEL, tr("Potvrdit", "Confirm"), Gtk.ResponseType.OK)
    area = box.get_content_area()
    area.set_border_width(18)
    area.set_spacing(12)
    detail = Gtk.Label(label=req["detail"])
    detail.set_line_wrap(True)
    detail.set_max_width_chars(65)
    area.add(detail)
    entries = {}

    def from_file(_, entry, name):
        path = choose(box)
        if not path:
            return
        try:
            with open(path, "rb") as stream:
                raw = stream.read(24577)
            if len(raw) > 24576:
                raise ValueError()
            value = base64.b64encode(raw).decode() if name.endswith("Base64") else raw.decode("utf-8-sig")
            if "\x00" in value:
                raise ValueError()
            entry.set_text(value)
        except (OSError, ValueError):
            entry.set_text("")
            entry.set_placeholder_text(tr("Chyba souboru nebo velikost nad 24 KiB", "File error or size exceeds 24 KiB"))

    for field in req["fields"]:
        area.add(Gtk.Label(label=field["label"] + (tr(" (volitelné)", " (optional)") if field["optional"] else "")))
        row = Gtk.Box(spacing=8)
        entry = Gtk.Entry()
        entry.set_visibility(False)
        entry.set_max_length(24576)
        entry.set_property("truncate-multiline", False)
        entries[field["name"]] = entry
        row.pack_start(entry, True, True, 0)
        button = Gtk.Button(label=tr("Ze souboru…", "From file…"))
        button.connect("clicked", from_file, entry, field["name"])
        row.add(button)
        area.add(row)
    box.show_all()
    if box.run() != Gtk.ResponseType.OK:
        return None
    result = {k: v.get_text() for k, v in entries.items()}
    if req["pickFile"]:
        path = choose(box)
        if not path:
            return None
        result["path"] = path
    return result


def view():
    gi.require_version("WebKit2", "4.1")
    from gi.repository import WebKit2
    window = Gtk.Window(title=window_title(ENGLISH))
    window.set_default_size(1160, 800)
    window.connect("destroy", lambda *_: Gtk.main_quit())
    manager = WebKit2.UserContentManager()
    if not manager.register_script_message_handler("credBroker"):
        raise RuntimeError("Cannot initialize desktop channel")
    web = WebKit2.WebView(user_content_manager=manager, is_ephemeral=True)
    web.get_settings().set_enable_developer_extras(False)
    web.connect("context-menu", lambda *_: True)
    web.connect("permission-request", lambda _, request: (request.deny(), True)[1])

    def policy(_, decision, kind):
        if kind == WebKit2.PolicyDecisionType.NEW_WINDOW_ACTION:
            decision.ignore()
            return True
        if kind == WebKit2.PolicyDecisionType.NAVIGATION_ACTION:
            uri = decision.get_navigation_action().get_request().get_uri()
            if uri.split("#")[0] != ORIGIN:
                decision.ignore()
                return True
        return False

    def receive(_, result):
        if (web.get_uri() or "").split("#")[0] == ORIGIN:
            msg = result.get_js_value().to_string()
            if len(msg) <= 512000 and "\n" not in msg and "\r" not in msg:
                print(msg, flush=True)

    def update(packet):
        if packet is None:
            Gtk.main_quit()
        elif "html" in packet:
            match = re.search(r'<html\b[^>]*\blang\s*=\s*["\']?([^\s"\'>]+)', packet["html"], re.I)
            if match:
                window.set_title(window_title(match.group(1).lower().split("-")[0] == "en"))
            web.load_html(packet["html"], ORIGIN + packet["fragment"])
        else:
            script = "window.cbReceive(" + json.dumps(json.loads(packet["reply"])) + ")"
            web.evaluate_javascript(script, -1, None, None, None, None, None)
        return False

    def read():
        try:
            for line in sys.stdin:
                GLib.idle_add(update, json.loads(line))
        finally:
            GLib.idle_add(update, None)

    manager.connect("script-message-received::credBroker", receive)
    web.connect("decide-policy", policy)
    try:
        bus = Gio.bus_get_sync(Gio.BusType.SESSION, None)
        def locked(_, sender, path, interface, signal, params):
            if params.unpack()[0]:
                Gtk.main_quit()
        for name in ("org.freedesktop.ScreenSaver", "org.gnome.ScreenSaver"):
            bus.signal_subscribe(name, name, "ActiveChanged", None, None,
                                 Gio.DBusSignalFlags.NONE, locked)
    except GLib.Error:
        pass
    window.add(web)
    window.show_all()
    threading.Thread(target=read, daemon=True).start()
    Gtk.main()


if sys.argv[1] == "dialog":
    print(json.dumps(dialog(json.loads(sys.stdin.readline()))), flush=True)
else:
    view()
