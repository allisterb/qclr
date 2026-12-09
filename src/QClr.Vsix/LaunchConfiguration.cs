namespace QClr.Vsix
{
    using System;
    using System.IO;
    using System.Linq;
    using System.Text.RegularExpressions;
    using Newtonsoft.Json.Linq;

    /// <summary>
    /// The launch configuration "Debug on QNX" hands qclr-debug (task 0015): the same JSON as a VS Code launch.json entry
    /// (task 0013, "Launch configuration"), from the project, the active configuration and, when there is one, the
    /// project's launchSettings.json profile whose <c>commandName</c> is <c>QClr</c>.
    /// </summary>
    public static class LaunchConfiguration
    {
        #region Methods
        /// <summary>The launch request's arguments for <paramref name="project"/> (absolute), as JSON.</summary>
        public static string For(string project, string configuration, string? launchSettingsJson = null)
        {
            var config = new JObject
            {
                ["type"] = "qclr",
                ["request"] = "launch",
                ["name"] = $"QCLR: debug {Path.GetFileNameWithoutExtension(project)} on QNX",
                ["project"] = project,
                ["configuration"] = configuration
            };
            if (Profile(launchSettingsJson) is JObject profile)
                foreach (var name in ProfileProperties)
                    if (profile[name] is JToken value && value.Type != JTokenType.Null) config[name] = value.DeepClone();
            return config.ToString(Newtonsoft.Json.Formatting.None);
        }

        /// <summary>
        /// The first profile of a launchSettings.json whose <c>commandName</c> is <c>QClr</c>, or null (also for text that
        /// isn't JSON: a broken file shouldn't stop a launch).
        /// </summary>
        public static JObject? Profile(string? launchSettingsJson)
        {
            if (launchSettingsJson is not { } text || string.IsNullOrWhiteSpace(text)) return null;
            try
            {
                return (JObject.Parse(text)["profiles"] as JObject)?.Properties().Select(p => p.Value).OfType<JObject>()
                    .FirstOrDefault(p => string.Equals((string?)p["commandName"], CommandName, StringComparison.OrdinalIgnoreCase));
            }
            catch (Newtonsoft.Json.JsonException)
            {
                return null;
            }
        }

        /// <summary>
        /// Whether a project file's text uses QClr.Sdk: <c>Sdk="QClr.Sdk[/version]"</c>, <c>&lt;Sdk Name="QClr.Sdk"</c> (the
        /// VS Code extension's rule), or an import of its <c>Sdk\Sdk.props</c> by path, as projects inside the QCLR
        /// repository do.
        /// </summary>
        public static bool UsesQClrSdk(string? projectText) => projectText != null && (UsesSdk.IsMatch(projectText) || Tier0Launch.ImportsQClrSdk(projectText));
        #endregion

        #region Fields
        /// <summary>The launchSettings.json <c>commandName</c> of a QCLR profile.</summary>
        public const string CommandName = "QClr";

        // What a profile may set, with the VS Code configuration's names
        private static readonly string[] ProfileProperties = { "target", "framework", "args", "noBuild", "assemblyName", "justMyCode" };

        private static readonly Regex UsesSdk = new Regex(@"\bSdk\s*=\s*""QClr\.Sdk[/""]|<Sdk\s+Name\s*=\s*""QClr\.Sdk""");
        #endregion
    }
}
