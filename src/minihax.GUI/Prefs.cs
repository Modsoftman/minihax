// SPDX-License-Identifier: MIT
//
// The window's preferences, kept in ~/.minihax/prefs.json (see MinihaxHome), beside the
// memory: which parts of the window are shown, each panel's zoom, the column widths, the
// window's height and position, the model with its reasoning settings, and which parts of the
// system context are left out. The window reads the file when
// it opens and writes it when it closes. Preferences are a convenience, so a file that cannot
// be read gives the defaults, and one that cannot be written is left as it was.

using System.IO;
using System.Text.Json;

// What the file holds. A setting the file leaves out keeps the default given here, so a file
// written by hand, or by an older minihax, still works. Sizes are in pixels at 100% display
// scale, so the window looks the same on a display with another scale.
class Prefs {
    public ViewPrefs View { get; set; } = new ViewPrefs();
    public ModelPrefs Model { get; set; } = new ModelPrefs();
    public SystemContextPrefs SystemContext { get; set; } = new SystemContextPrefs();

    static readonly JsonSerializerOptions Options = new JsonSerializerOptions {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    // In minihax's own folder, like the memory, so it is the same in every project.
    public static string FilePath => Path.Combine(MinihaxHome.Folder, "prefs.json");

    // Reads the file. With no file there is nothing to say; a file that cannot be read gives
    // the defaults and says why in error, for the log.
    public static Prefs Load(out string error) {
        error = null;
        if(!File.Exists(FilePath)) {
            return new Prefs();
        }
        try {
            return JsonSerializer.Deserialize<Prefs>(File.ReadAllText(FilePath), Options)
                ?? new Prefs();
        } catch(JsonException ex) {
            error = $"Preferences: could not read {FilePath}, so the defaults: {ex.Message}";
        } catch(IOException ex) {
            error = $"Preferences: could not read {FilePath}, so the defaults: {ex.Message}";
        }
        return new Prefs();
    }

    // Writes the file, and its folder if need be. Returns why it could not, or null.
    public string Save() {
        try {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Options) + "\n");
            return null;
        } catch(IOException ex) {
            return ex.Message;
        } catch(System.UnauthorizedAccessException ex) {
            return ex.Message;
        }
    }
}

// The View menu's check boxes, the zoom of each panel, and the sizes of the columns and the
// window. A width or height of 0 means the one minihax starts with.
class ViewPrefs {
    public bool InternalLog { get; set; } = true;
    public bool SelectedEntry { get; set; } = true;
    public bool Context { get; set; } = true;
    public bool Usage { get; set; } = true;
    // Whether the context panel's system prompt block is open, kept while it has 0 parts.
    public bool SystemPromptOpen { get; set; }

    // The web pages' zoom factors (1 is unzoomed), and the log's and Selected entry's font
    // sizes in points (0 is the starting size), which is how Ctrl+wheel zooms each of them.
    public double ConversationZoom { get; set; } = 1;
    public double ContextZoom { get; set; } = 1;
    public double UsageZoom { get; set; } = 1;
    public double TimelineZoom { get; set; } = 1;
    public float InternalLogFontSize { get; set; }
    public float SelectedEntryFontSize { get; set; }

    // Each column's width, kept for a hidden column too, so it comes back at that width.
    public int ConversationWidth { get; set; }
    public int LogWidth { get; set; }
    public int ContextWidth { get; set; }
    public int UsageWidth { get; set; }
    // The internal log's height above the Selected entry box.
    public int LogHeight { get; set; }

    // The window's height when it is not maximized. Its width is the columns'.
    public int WindowHeight { get; set; }
    public bool Maximized { get; set; }
    // The display the window was on, by its device name (such as \\.\DISPLAY2), and where
    // its top left corner was when not maximized: in that display's own pixels, from the top
    // left of its working area. Null opens the window centred on the display with the mouse.
    public string Screen { get; set; }
    public int WindowLeft { get; set; }
    public int WindowTop { get; set; }
}

// The model and its reasoning settings, as the Model menu and the /model, /effort and /summary
// commands set them. Null means minihax's default. As in the commands, an effort of "model"
// leaves effort out of requests, and a summary of "off" leaves the summary out. A verbosity
// of "api" leaves verbosity out, so the API's default applies.
class ModelPrefs {
    public string Model { get; set; }
    public string Effort { get; set; }
    public string Summary { get; set; }
    public string Verbosity { get; set; }
}

// The System Context menu: the names of the parts left out of every request (from
// SystemContext.PartNames). Model guidance is used only when it is missing from the list and Fixed
// guidance is in it. Empty, the default, sends every part but Model guidance.
class SystemContextPrefs {
    public string[] Omitted { get; set; } = new string[0];
}
