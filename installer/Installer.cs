// GigaChat provider installer for OpenCode.
//
// Build (no SDK needed, Windows ships the compiler):
//   powershell -ExecutionPolicy Bypass -File installer\build.ps1
//
// Installs:
//   %USERPROFILE%\.config\opencode\plugins\gigachat\index.ts
//   %USERPROFILE%\.config\opencode\certs\russian-trusted-ca.pem
//   %USERPROFILE%\.config\opencode\gigachat.key
//   and patches %USERPROFILE%\.config\opencode\opencode.json
//
// The authorization key is never stored in this program; it is asked for at run time.

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Reflection;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

[assembly: AssemblyTitle("GigaChat for OpenCode Setup")]
[assembly: AssemblyDescription("Installs the GigaChat provider for OpenCode")]
[assembly: AssemblyProduct("GigaChat for OpenCode")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]

internal static class Installer
{
    private const string ProviderId = "gigachat";
    private const string ProxyUrl = "http://127.0.0.1:47822/v1";
    private const string PluginResource = "GigaChat.IndexTs";
    private const string CaResource = "GigaChat.CaPem";

    private static string configDir;
    private static string pluginDir;

    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        Console.Title = "GigaChat for OpenCode — установка";

        bool validate = true;
        bool uninstall = false;
        string overrideDir = null;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg == "--no-validate") validate = false;
            else if (arg == "--uninstall") uninstall = true;
            else if (arg == "--config" && i + 1 < args.Length) overrideDir = args[++i];
            else if (arg == "--help" || arg == "-h" || arg == "/?")
            {
                PrintUsage();
                return 0;
            }
        }

        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        configDir = string.IsNullOrEmpty(overrideDir) ? Path.Combine(home, ".config", "opencode") : Path.GetFullPath(overrideDir);
        pluginDir = Path.Combine(configDir, "plugins", "gigachat");

        Banner();

        try
        {
            if (uninstall)
            {
                Uninstall();
                return Finish();
            }

            Install(validate);
            return Finish();
        }
        catch (Exception error)
        {
            Console.WriteLine();
            Console.WriteLine("Ошибка: " + error.Message);
            Console.WriteLine(error.GetType().Name);
            Console.WriteLine();
            Console.WriteLine("Ничего страшного не сломалось: существующие файлы не удалялись.");
            return Finish(1);
        }
    }

    private static void Banner()
    {
        Console.WriteLine("==============================================");
        Console.WriteLine("  GigaChat для OpenCode — установщик");
        Console.WriteLine("==============================================");
        Console.WriteLine();
        Console.WriteLine("Установит провайдер GigaChat в OpenCode.");
        Console.WriteLine("Нужен только ключ авторизации Sber.");
        Console.WriteLine();
    }

    private static void Install(bool validate)
    {
        Directory.CreateDirectory(pluginDir);
        Directory.CreateDirectory(Path.Combine(configDir, "certs"));

        string keyPath = Path.Combine(configDir, "gigachat.key");
        string existing = ReadTextIfExists(keyPath);
        if (!string.IsNullOrEmpty(existing))
        {
            Console.WriteLine("Ключ уже установлен. Нажмите Enter, чтобы оставить его,");
            Console.WriteLine("или вставьте новый ключ и нажмите Enter.");
        }

        string key = Environment.GetEnvironmentVariable("GIGACHAT_AUTH_KEY");
        if (!string.IsNullOrEmpty(key))
        {
            Console.WriteLine("Ключ взят из переменной GIGACHAT_AUTH_KEY.");
        }
        else
        {
            key = ReadSecret("Ключ авторизации GigaChat: ");
            if (string.IsNullOrEmpty(key))
            {
                key = existing;
                if (string.IsNullOrEmpty(key))
                    throw new InvalidOperationException("Ключ не введён.");
                Console.WriteLine("Оставляю текущий ключ.");
            }
        }

        key = CleanKey(key);

        if (validate)
        {
            Console.Write("Проверяю ключ в Sber... ");
            X509Certificate2Collection authorities = LoadAuthorities();
            string problem;
            bool ok = ValidateKey(key, authorities, out problem);
            if (ok)
                Console.WriteLine("OK");
            else
            {
                Console.WriteLine("не удалось.");
                if (!string.IsNullOrEmpty(problem)) Console.WriteLine("  " + problem);
                Console.Write("Сохранить ключ всё равно? [Y/n]: ");
                string answer = (Console.ReadLine() ?? "").Trim().ToLowerInvariant();
                if (answer == "n" || answer == "no" || answer == "н" || answer == "нет")
                    throw new InvalidOperationException("Установка отменена.");
            }
        }

        WriteText(keyPath, key + Environment.NewLine);

        string caPem = ReadResource(CaResource);
        WriteText(Path.Combine(configDir, "certs", "russian-trusted-ca.pem"), caPem);
        WriteText(Path.Combine(pluginDir, "index.ts"), ReadResource(PluginResource));
        WriteText(Path.Combine(pluginDir, "README.md"), PluginReadme());

        PatchConfig();

        Console.WriteLine();
        Console.WriteLine("Готово.");
        Console.WriteLine();
        Console.WriteLine("Плагин:  " + pluginDir);
        Console.WriteLine("Ключ:    " + keyPath);
        Console.WriteLine("Конфиг:  " + Path.Combine(configDir, "opencode.json"));
        Console.WriteLine();
        Console.WriteLine("Перезапустите OpenCode (или выполните /reload), затем выберите");
        Console.WriteLine("модель GigaChat в /models.");
    }

    private static void Uninstall()
    {
        Console.WriteLine("Удаляю плагин GigaChat...");
        if (Directory.Exists(pluginDir)) Directory.Delete(pluginDir, true);

        string keyPath = Path.Combine(configDir, "gigachat.key");
        if (File.Exists(keyPath)) File.Delete(keyPath);

        PatchConfigRemove();
        Console.WriteLine("Готово. Файлы плагина и ключ удалены, конфиг очищен.");
    }

    private static int Finish(int code = 0)
    {
        if (Environment.GetEnvironmentVariable("GIGACHAT_NO_PAUSE") == "1") return code;
        Console.WriteLine();
        Console.WriteLine("Нажмите любую клавишу, чтобы закрыть окно...");
        try { Console.ReadKey(true); } catch { }
        return code;
    }

    private static void PrintUsage()
    {
        Console.WriteLine("GigaChat для OpenCode");
        Console.WriteLine();
        Console.WriteLine("  GigaChat-Setup.exe                 установить и спросить ключ");
        Console.WriteLine("  GigaChat-Setup.exe --no-validate   не проверять ключ по сети");
        Console.WriteLine("  GigaChat-Setup.exe --uninstall     удалить плагин и ключ");
        Console.WriteLine("  GigaChat-Setup.exe --config DIR    другой каталог opencode");
    }

    private static string CleanKey(string value)
    {
        if (value == null) return "";
        value = value.Trim();
        if (value.Length >= 2 && value[0] == '"' && value[value.Length - 1] == '"')
            value = value.Substring(1, value.Length - 2).Trim();
        if (value.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
            value = value.Substring(6).Trim();
        return value;
    }

    private static string ReadSecret(string prompt)
    {
        Console.Write(prompt);
        StringBuilder text = new StringBuilder();
        while (true)
        {
            ConsoleKeyInfo info = Console.ReadKey(true);
            if (info.Key == ConsoleKey.Enter)
            {
                Console.WriteLine();
                break;
            }
            if (info.Key == ConsoleKey.Backspace)
            {
                if (text.Length > 0)
                {
                    text.Length--;
                    Console.Write("\b \b");
                }
                continue;
            }
            if (info.Key == ConsoleKey.Escape)
            {
                Console.WriteLine();
                return "";
            }
            if (!char.IsControl(info.KeyChar))
            {
                text.Append(info.KeyChar);
                Console.Write("*");
            }
        }
        return text.ToString().Trim();
    }

    private static X509Certificate2Collection LoadAuthorities()
    {
        X509Certificate2Collection result = new X509Certificate2Collection();
        string pem = ReadResource(CaResource);
        MatchCollection matches = Regex.Matches(pem, "-----BEGIN CERTIFICATE-----[\\s\\S]*?-----END CERTIFICATE-----");
        foreach (Match match in matches)
        {
            string body = Regex.Replace(match.Value, "-----[^-]+-----", "");
            body = body.Replace("\r", "").Replace("\n", "").Trim();
            try { result.Add(new X509Certificate2(Convert.FromBase64String(body))); }
            catch { }
        }
        return result;
    }

    private static bool ValidateKey(string key, X509Certificate2Collection authorities, out string problem)
    {
        problem = null;
        ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
        RemoteCertificateValidationCallback previous = ServicePointManager.ServerCertificateValidationCallback;
        ServicePointManager.ServerCertificateValidationCallback = delegate(object sender, X509Certificate certificate, X509Chain chain, SslPolicyErrors errors)
        {
            if (errors == SslPolicyErrors.None) return true;
            try
            {
                X509Certificate2 leaf = new X509Certificate2(certificate);
                X509Chain custom = new X509Chain();
                custom.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                custom.ChainPolicy.VerificationFlags = X509VerificationFlags.AllowUnknownCertificateAuthority;
                foreach (X509Certificate2 authority in authorities) custom.ChainPolicy.ExtraStore.Add(authority);
                return custom.Build(leaf);
            }
            catch
            {
                return false;
            }
        };

        try
        {
            HttpWebRequest request = (HttpWebRequest)WebRequest.Create("https://ngw.devices.sberbank.ru:9443/api/v2/oauth");
            request.Method = "POST";
            request.ContentType = "application/x-www-form-urlencoded";
            request.Accept = "application/json";
            request.Timeout = 20000;
            request.ReadWriteTimeout = 20000;
            request.Headers["RqUID"] = Guid.NewGuid().ToString();
            request.Headers["Authorization"] = "Basic " + key;

            byte[] body = Encoding.UTF8.GetBytes("scope=GIGACHAT_API_PERS");
            request.ContentLength = body.Length;
            using (Stream stream = request.GetRequestStream()) stream.Write(body, 0, body.Length);

            using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
            {
                int status = (int)response.StatusCode;
                return status >= 200 && status < 300;
            }
        }
        catch (WebException error)
        {
            HttpWebResponse response = error.Response as HttpWebResponse;
            if (response != null)
            {
                problem = "Sber ответил HTTP " + (int)response.StatusCode + " — ключ, скорее всего, неверный.";
                response.Close();
            }
            else
            {
                problem = "Нет связи с Sber (" + error.Status + "). Ключ сохранён не будет проверен.";
            }
            return false;
        }
        finally
        {
            ServicePointManager.ServerCertificateValidationCallback = previous;
        }
    }

    // ------------------------------------------------------------------ config

    private static void PatchConfig()
    {
        string path = Path.Combine(configDir, "opencode.json");
        Dictionary<string, object> root;

        if (File.Exists(path))
        {
            string text = File.ReadAllText(path, Encoding.UTF8);
            File.WriteAllText(path + ".bak", text, new UTF8Encoding(false));
            root = ParseJson(text);
            if (root == null) throw new InvalidOperationException("Не удалось разобрать " + path + ". Исправьте JSON и запустите снова.");
        }
        else
        {
            root = new Dictionary<string, object>();
        }

        if (!root.ContainsKey("$schema")) root["$schema"] = "https://opencode.ai/config.json";

        Dictionary<string, object> providers = ObjectAt(root, "providers");
        providers[ProviderId] = ProviderConfig();

        string pluginPath = pluginDir.Replace('\\', '/');
        List<object> plugins = new List<object>();
        object existingPlugins;
        System.Collections.IEnumerable existingList = null;
        if (root.TryGetValue("plugins", out existingPlugins) && !(existingPlugins is string))
            existingList = existingPlugins as System.Collections.IEnumerable;
        if (existingList != null)
        {
            foreach (object item in existingList)
                if (item != null) plugins.Add(item);
        }
        bool hasPlugin = false;
        foreach (object item in plugins)
        {
            string s = item as string;
            if (s != null && s.Replace('\\', '/').TrimEnd('/') == pluginPath) hasPlugin = true;
        }
        if (!hasPlugin) plugins.Add(pluginPath);
        root["plugins"] = plugins.ToArray();

        Dictionary<string, object> experimental = ObjectAt(root, "experimental");
        Dictionary<string, object> imageGenerate = ObjectAt(experimental, "image_generate");
        imageGenerate["model"] = ProviderId + "/GigaChat-2-Max-Image";

        WriteText(path, Serialize(root));
    }

    private static void PatchConfigRemove()
    {
        string path = Path.Combine(configDir, "opencode.json");
        if (!File.Exists(path)) return;

        Dictionary<string, object> root = ParseJson(File.ReadAllText(path, Encoding.UTF8));
        if (root == null) return;

        object providersRaw;
        if (root.TryGetValue("providers", out providersRaw) && providersRaw is Dictionary<string, object>)
        {
            Dictionary<string, object> providers = (Dictionary<string, object>)providersRaw;
            providers.Remove(ProviderId);
        }

        object pluginsRaw;
        string pluginPath = pluginDir.Replace('\\', '/');
        System.Collections.IEnumerable pluginList = null;
        if (root.TryGetValue("plugins", out pluginsRaw) && !(pluginsRaw is string))
            pluginList = pluginsRaw as System.Collections.IEnumerable;
        if (pluginList != null)
        {
            List<object> kept = new List<object>();
            foreach (object item in pluginList)
            {
                string s = item as string;
                if (s != null && s.Replace('\\', '/').TrimEnd('/') == pluginPath) continue;
                kept.Add(item);
            }
            root["plugins"] = kept.ToArray();
        }

        object experimentalRaw;
        if (root.TryGetValue("experimental", out experimentalRaw) && experimentalRaw is Dictionary<string, object>)
        {
            Dictionary<string, object> experimental = (Dictionary<string, object>)experimentalRaw;
            object imageRaw;
            if (experimental.TryGetValue("image_generate", out imageRaw) && imageRaw is Dictionary<string, object>)
            {
                Dictionary<string, object> image = (Dictionary<string, object>)imageRaw;
                object modelRaw;
                if (image.TryGetValue("model", out modelRaw) && modelRaw is string && ((string)modelRaw).StartsWith(ProviderId + "/", StringComparison.Ordinal))
                    image.Remove("model");
                if (image.Count == 0) experimental.Remove("image_generate");
            }
            if (experimental.Count == 0) root.Remove("experimental");
        }

        WriteText(path, Serialize(root));
    }

    private static Dictionary<string, object> ProviderConfig()
    {
        Dictionary<string, object> provider = new Dictionary<string, object>();
        provider["name"] = "GigaChat";
        provider["package"] = "@opencode/ai/providers/openai-compatible";

        Dictionary<string, object> settings = new Dictionary<string, object>();
        settings["baseURL"] = ProxyUrl;
        settings["apiKey"] = "oauth-managed-by-plugin";
        provider["settings"] = settings;

        Dictionary<string, object> compatibility = new Dictionary<string, object>();
        compatibility["maxTokensField"] = "max_tokens";
        compatibility["streamUsage"] = false;
        provider["compatibility"] = compatibility;

        Dictionary<string, object> models = new Dictionary<string, object>();

        Dictionary<string, object> image = Model("GigaChat 2 Max (image)", "image", false, 8192, 1);
        image["package"] = "@opencode/ai/providers/openai-compatible/images";
        Dictionary<string, object> imageCapabilities = (Dictionary<string, object>)image["capabilities"];
        imageCapabilities["input"] = new object[] { "text" };
        imageCapabilities["output"] = new object[] { "image" };
        models["GigaChat-2-Max-Image"] = image;

        models["GigaChat-3-Ultra"] = Model("GigaChat 3 Ultra", null, true, 131072, 8192);
        models["GigaChat-3-Pro"] = Model("GigaChat 3 Pro", null, true, 131072, 8192);
        models["GigaChat-3-Lightning"] = Model("GigaChat 3 Lightning", null, true, 131072, 8192);
        models["GigaChat-2-Max"] = Model("GigaChat 2 Max", null, true, 131072, 8192);
        models["GigaChat-2-Pro"] = Model("GigaChat 2 Pro", null, true, 131072, 8192);
        models["GigaChat-2"] = Model("GigaChat 2", null, true, 131072, 8192);

        provider["models"] = models;
        return provider;
    }

    private static Dictionary<string, object> Model(string name, string type, bool tools, int context, int output)
    {
        Dictionary<string, object> model = new Dictionary<string, object>();
        model["name"] = name;
        if (type != null) model["type"] = type;

        Dictionary<string, object> capabilities = new Dictionary<string, object>();
        capabilities["tools"] = tools;
        capabilities["input"] = new object[] { "text" };
        capabilities["output"] = new object[] { "text" };
        model["capabilities"] = capabilities;

        Dictionary<string, object> limit = new Dictionary<string, object>();
        limit["context"] = context;
        limit["output"] = output;
        model["limit"] = limit;
        return model;
    }

    private static Dictionary<string, object> ObjectAt(Dictionary<string, object> parent, string key)
    {
        object value;
        if (parent.TryGetValue(key, out value))
        {
            Dictionary<string, object> existing = value as Dictionary<string, object>;
            if (existing != null) return existing;
        }
        Dictionary<string, object> created = new Dictionary<string, object>();
        parent[key] = created;
        return created;
    }

    // -------------------------------------------------------------------- json

    private static Dictionary<string, object> ParseJson(string text)
    {
        try
        {
            string cleaned = StripJsonComments(text);
            cleaned = StripTrailingCommas(cleaned);
            JavaScriptSerializer serializer = new JavaScriptSerializer();
            serializer.MaxJsonLength = int.MaxValue;
            serializer.RecursionLimit = 200;
            return serializer.Deserialize<Dictionary<string, object>>(cleaned);
        }
        catch
        {
            return null;
        }
    }

    private static string Serialize(Dictionary<string, object> root)
    {
        JavaScriptSerializer serializer = new JavaScriptSerializer();
        serializer.MaxJsonLength = int.MaxValue;
        serializer.RecursionLimit = 200;
        return Pretty(serializer.Serialize(root)) + Environment.NewLine;
    }

    private static string StripJsonComments(string text)
    {
        StringBuilder output = new StringBuilder(text.Length);
        bool inString = false;
        bool escaped = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (inString)
            {
                output.Append(c);
                if (escaped) escaped = false;
                else if (c == '\\') escaped = true;
                else if (c == '"') inString = false;
                continue;
            }
            if (c == '"')
            {
                inString = true;
                output.Append(c);
                continue;
            }
            if (c == '/' && i + 1 < text.Length && text[i + 1] == '/')
            {
                while (i < text.Length && text[i] != '\n') i++;
                output.Append('\n');
                continue;
            }
            if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < text.Length && !(text[i] == '*' && text[i + 1] == '/')) i++;
                i++;
                continue;
            }
            output.Append(c);
        }
        return output.ToString();
    }

    private static string StripTrailingCommas(string text)
    {
        StringBuilder output = new StringBuilder(text.Length);
        bool inString = false;
        bool escaped = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (inString)
            {
                output.Append(c);
                if (escaped) escaped = false;
                else if (c == '\\') escaped = true;
                else if (c == '"') inString = false;
                continue;
            }
            if (c == '"')
            {
                inString = true;
                output.Append(c);
                continue;
            }
            if (c == ',')
            {
                int next = NextNonSpace(text, i + 1);
                if (next >= 0 && (text[next] == '}' || text[next] == ']')) continue;
            }
            output.Append(c);
        }
        return output.ToString();
    }

    private static string Pretty(string json)
    {
        StringBuilder output = new StringBuilder(json.Length + 256);
        int indent = 0;
        bool inString = false;
        bool escaped = false;
        for (int i = 0; i < json.Length; i++)
        {
            char c = json[i];
            if (inString)
            {
                output.Append(c);
                if (escaped) escaped = false;
                else if (c == '\\') escaped = true;
                else if (c == '"') inString = false;
                continue;
            }
            if (c == '"')
            {
                inString = true;
                output.Append(c);
                continue;
            }
            if (c == '{' || c == '[')
            {
                output.Append(c);
                int next = NextNonSpace(json, i + 1);
                if (next >= 0 && ((c == '{' && json[next] == '}') || (c == '[' && json[next] == ']')))
                {
                    output.Append(json[next]);
                    i = next;
                    continue;
                }
                indent++;
                output.Append('\n');
                output.Append(new string(' ', indent * 2));
                continue;
            }
            if (c == '}' || c == ']')
            {
                indent--;
                output.Append('\n');
                output.Append(new string(' ', indent * 2));
                output.Append(c);
                continue;
            }
            if (c == ',')
            {
                output.Append(",\n");
                output.Append(new string(' ', indent * 2));
                continue;
            }
            if (c == ':')
            {
                output.Append(": ");
                continue;
            }
            if (c == ' ' || c == '\n' || c == '\r' || c == '\t') continue;
            output.Append(c);
        }
        return output.ToString();
    }

    private static int NextNonSpace(string text, int index)
    {
        while (index < text.Length && char.IsWhiteSpace(text[index])) index++;
        return index < text.Length ? index : -1;
    }

    // ------------------------------------------------------------------- files

    private static string ReadResource(string name)
    {
        Assembly assembly = Assembly.GetExecutingAssembly();
        using (Stream stream = assembly.GetManifestResourceStream(name))
        {
            if (stream == null) throw new InvalidOperationException("Встроенный ресурс не найден: " + name);
            using (StreamReader reader = new StreamReader(stream, Encoding.UTF8))
                return reader.ReadToEnd();
        }
    }

    private static string ReadTextIfExists(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8).Trim() : null; }
        catch { return null; }
    }

    private static void WriteText(string path, string text)
    {
        string parent = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
        File.WriteAllText(path, text, new UTF8Encoding(false));
    }

    private static string PluginReadme()
    {
        return "# GigaChat provider for OpenCode\r\n" +
               "\r\n" +
               "Installed by GigaChat-Setup.exe.\r\n" +
               "The authorization key lives in ~/.config/opencode/gigachat.key.\r\n" +
               "Provider and models are declared in ~/.config/opencode/opencode.json.\r\n";
    }
}
