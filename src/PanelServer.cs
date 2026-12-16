// The link to the Slab Mover symbiote: a small HTTP server on 127.0.0.1 that the side panel polls and sends
// commands to (as DungeonSlabForge's panel talks to its forge helper).
//
// Who may ask: only this machine (it listens on 127.0.0.1), only pages from this machine or a symbiote (Origin), and
// only with the token, which the plugin writes into the symbiote's own folder (connection.js) for the panel to load.
// Requests are taken off the network thread and answered on Unity's main thread, where the board can be touched.
//
//   GET  /state?token=T                     the panel's view of things (PanelState)
//   POST /cmd   {token, op, name, ...}      do something; answers {ok, message}
// POST bodies are sent as text/plain, so the browser needs no preflight.

using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Text;
using UnityEngine;

namespace SlabMover
{
    public class PanelServer : IDisposable
    {
        private readonly HttpListener _listener = new HttpListener();
        private readonly ConcurrentQueue<HttpListenerContext> _waiting = new ConcurrentQueue<HttpListenerContext>();
        private readonly string _token;

        public PanelServer(int port, string token)
        {
            _token = token;
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();
            _listener.BeginGetContext(Accept, null);
        }

        private void Accept(IAsyncResult result)
        {
            try
            {
                _waiting.Enqueue(_listener.EndGetContext(result));
            }
            catch (Exception)
            {
                if (!_listener.IsListening) return;
            }
            try
            {
                _listener.BeginGetContext(Accept, null);
            }
            catch (Exception)
            {
                // stopped
            }
        }

        /// <summary>Answers what has come in; call from the main thread.</summary>
        public void Serve(Func<string> state, Func<Command, string> command)
        {
            while (_waiting.TryDequeue(out var ctx))
            {
                try
                {
                    Answer(ctx, state, command);
                }
                catch (Exception e)
                {
                    SlabMoverPlugin.Log.LogWarning($"Panel request failed: {e.Message}");
                    try { ctx.Response.Abort(); } catch { /* gone */ }
                }
            }
        }

        private void Answer(HttpListenerContext ctx, Func<string> state, Func<Command, string> command)
        {
            var req = ctx.Request;
            string origin = req.Headers["Origin"];
            if (!LocalOrigin(origin))
            {
                Send(ctx, origin, 403, "{\"error\":\"not from this machine\"}");
                return;
            }
            if (req.HttpMethod == "OPTIONS")
            {
                ctx.Response.AddHeader("Access-Control-Allow-Methods", "GET, POST");
                ctx.Response.AddHeader("Access-Control-Allow-Headers", "content-type");
                Send(ctx, origin, 204, "");
                return;
            }
            string path = req.Url.AbsolutePath;
            if (req.HttpMethod == "GET" && path == "/state")
            {
                if (req.QueryString["token"] != _token) Send(ctx, origin, 403, "{\"error\":\"bad token\"}");
                else Send(ctx, origin, 200, state());
                return;
            }
            if (req.HttpMethod == "POST" && path == "/cmd")
            {
                string body;
                using (var reader = new StreamReader(req.InputStream, Encoding.UTF8)) body = reader.ReadToEnd();
                Command cmd = null;
                try
                {
                    if (Json.Parse(body) is System.Collections.Generic.Dictionary<string, object> o)
                        cmd = new Command
                        {
                            token = o.GetStr("token"), op = o.GetStr("op"), name = o.GetStr("name"), newName = o.GetStr("newName"),
                            x = (float)o.GetNum("x"), y = (float)o.GetNum("y"), z = (float)o.GetNum("z"),
                        };
                }
                catch (FormatException)
                {
                    // not JSON: refused below
                }
                if (cmd == null || cmd.token != _token) Send(ctx, origin, 403, "{\"error\":\"bad token\"}");
                else Send(ctx, origin, 200, command(cmd));
                return;
            }
            Send(ctx, origin, 404, "{\"error\":\"no such thing\"}");
        }

        private static void Send(HttpListenerContext ctx, string origin, int status, string json)
        {
            var res = ctx.Response;
            res.StatusCode = status;
            res.ContentType = "application/json";
            res.AddHeader("Cache-Control", "no-store");
            if (!string.IsNullOrEmpty(origin))
            {
                res.AddHeader("Access-Control-Allow-Origin", origin);
                res.AddHeader("Access-Control-Allow-Private-Network", "true");
                res.AddHeader("Vary", "Origin");
            }
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            res.ContentLength64 = bytes.Length;
            if (bytes.Length > 0) res.OutputStream.Write(bytes, 0, bytes.Length);
            res.Close();
        }

        /// <summary>Pages on this machine, symbiotes, and requests no page made.</summary>
        private static bool LocalOrigin(string origin)
        {
            if (string.IsNullOrEmpty(origin) || origin == "null") return true;
            if (!Uri.TryCreate(origin, UriKind.Absolute, out var u)) return false;
            return (u.Scheme == "http" || u.Scheme == "talespire")
                   && (u.Host == "localhost" || u.Host == "127.0.0.1" || u.Host == "[::1]" || u.Host == "symbiote");
        }

        public void Dispose()
        {
            try { _listener.Stop(); _listener.Close(); } catch { /* already */ }
        }
    }

    [Serializable]
    public class Command
    {
        public string token, op, name, newName;
        public float x, y, z;
    }
}
