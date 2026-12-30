using System;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Unison.Loader;

internal static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        try
        {
            Environment.SetEnvironmentVariable("UNISON", null);
            Environment.SetEnvironmentVariable("UNISON_WINDOWS", null);
            if (args[0] == "absent")
                return AutomationLoader.TryStart() ? 1 : 0;
            var options = new AutomationLoaderOptions { AppName = "LoaderProbe", OnError = Console.Error.WriteLine };
            if (args[0] == "broken")
            {
                bool reported = false;
                options.OnError = e => { reported = true; throw e; };
                return !AutomationLoader.TryStart(options) && reported ? 0 : 1;
            }
            if (args[0] == "custom")
                options.RuntimeDirectory = "Custom/Automation";
            if (!AutomationLoader.TryStart(options) || !AutomationLoader.TryStart("Ignored") ||
                Environment.GetEnvironmentVariable("UNISON") != "1")
                throw new Exception("Startup or child inheritance failed.");

            try
            {
                System.Reflection.Assembly.Load("UnrelatedHostDependency");
                throw new Exception("Runtime dependencies leaked into the host.");
            }
            catch (FileNotFoundException) { }

            using var form = new Form();
            _ = form.Handle;
            Application.DoEvents();
            var endpoint = AppDomain.CurrentDomain.GetAssemblies().Single(a => a.GetName().Name == "Unison.Endpoint.WinForms")
                .GetType("Unison.Endpoint.WinForms.AutomationEndpoint");
            object current = endpoint.GetProperty("Current").GetValue(null);
            int port = (int)endpoint.GetProperty("Port").GetValue(current);
            if (args[0] == "requested" && File.ReadAllText(args[4]) != port.ToString())
                throw new Exception("Incorrect port file.");

            using var client = new TcpClient("127.0.0.1", port);
            using var stream = client.GetStream();
            string request = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ui.HelloAsync\",\"params\":[]}";
            byte[] data = Encoding.ASCII.GetBytes("Content-Length: " + request.Length + "\r\n\r\n" + request);
            stream.Write(data, 0, data.Length);
            var reply = new StringBuilder();
            var timeout = DateTime.UtcNow.AddSeconds(8);
            while (DateTime.UtcNow < timeout)
            {
                Application.DoEvents();
                if (stream.DataAvailable)
                {
                    byte[] buffer = new byte[4096];
                    reply.Append(Encoding.UTF8.GetString(buffer, 0, stream.Read(buffer, 0, buffer.Length)));
                    if (reply.ToString().Contains("LoaderProbe"))
                        return 0;
                }
                Thread.Sleep(10);
            }
            throw new Exception("Handshake failed: " + reply);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(e);
            return 1;
        }
    }
}
