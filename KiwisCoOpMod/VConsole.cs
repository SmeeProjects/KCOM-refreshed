/*
    Kiwi's Co-Op Mod for Half-Life: Alyx
    Copyright (c) 2022 KiwifruitDev
    All rights reserved.
    This software is licensed under the MIT License.
    -----------------------------------------------------------------------------
    THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
    IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
    FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
    AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
    LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
    OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
    SOFTWARE.
    -----------------------------------------------------------------------------
*/
using KiwisCoOpModCore;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using Websocket.Client;

namespace KiwisCoOpMod
{
    public class VConsole
    {
        private WebsocketClient? ws;
        private TcpClient? client;
        private NetworkStream? stream;
        private bool killed = false;
        // Filled from the websocket thread while VConsole is down and emptied by Connect.
        private readonly List<byte[]> commandQueue = new();
        // Guards stream, client, watcher, killed and commandQueue: the websocket thread writes
        // while Connect (UI or watcher thread) replaces the stream and flushes the queue (UPGRADE_PLAN.md B2).
        private readonly object sync = new();
        private StreamWatcher? watcher;
        public VConsole()
        {
        }
        public bool Connect(WebsocketClient ws)
        {
            this.ws = ws;
            return Connect();
        }
        public bool Connect()
        {
            WriteCommand("disconnect");
            // Check if the port is listening before attempting to connect
            System.Net.IPEndPoint[] endPoints = System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners();
            bool listening = false;
            foreach (System.Net.IPEndPoint endPoint in endPoints)
            {
                if (endPoint.Port == Settings.Default.VconsolePort)
                {
                    listening = true;
                    break;
                }
            }
            if (!listening)
                return false;
            TcpClient newClient;
            try
            {
                newClient = new TcpClient("127.0.0.1", Settings.Default.VconsolePort);
            }
            catch (SocketException)
            {
                // The game closed the port since the check above (e.g. while reconnecting).
                return false;
            }
            StreamWatcher newWatcher;
            lock (sync)
            {
                // Writers wait here, so nothing reaches the new stream before the focus packet
                // and the queued commands, and nothing is queued after the flush.
                client = newClient;
                stream = newClient.GetStream();
                newWatcher = new StreamWatcher(stream);
                newWatcher.MessageAvailable += MessageAvailable;
                newWatcher.Faulted += Faulted;
                watcher = newWatcher;
                killed = false;
                WriteWindowFocus(true);
                foreach (byte[] command in commandQueue)
                {
                    stream.Write(command);
                }
                commandQueue.Clear();
            }
            // Outside the lock: a read that fails at once raises Faulted, which takes it.
            newWatcher.SetWorking(true);
            return true;
        }

        private void MessageAvailable(object sender, MessageAvailableEventArgs e)
        {
            if(ws != null)
            {
                string command = e.MessageType.ToUpper();
                switch (command)
                {
                    case "PRNT":
                        string newMessage = VConsoleFraming.DecodePrint(e.Data).Replace("\n", "");
                        if(newMessage != "" && !newMessage.Contains("Command buffer full"))
                        {
                            /*
                            if (newMessage.Contains("Command buffer full"))
                            {
                                vcAmount += 1;
                                if (vcAmount >= 10)
                                {
                                    //Reconnect();
                                    vcAmount = 0;
                                }
                            }
                            else
                            {
                            */
                                Response input = new("print", newMessage);
                                input.timestamp = (long)DateTime.UtcNow.Subtract(DateTime.UnixEpoch).TotalSeconds;
                                ws.Send(JsonConvert.SerializeObject(input));
                            //}
                        }
                        break;
                }
            }
        }

        private void Faulted(object sender, Exception e)
        {
            lock (sync)
            {
                // Only the current connection's watcher matters, and not once Disconnect() ran.
                if (sender != watcher || killed)
                    return;
                Disconnect();
            }
            // Outside the lock: the handler reconnects, and may show a dialog while doing so.
            ConnectionLost?.Invoke(e);
        }

        // Raised when the game closed VConsole or the stream got out of sync (B4).
        // The connection is already closed: call Connect() again to reconnect.
        public event Action<Exception>? ConnectionLost;

        /*
        public void Reconnect()
        {
            killed = true;
            if (stream != null)
                stream.Close();
            if (client != null)
                client.Close();
            if (watcher != null)
                watcher.SetWorking(false);
            client = new TcpClient("127.0.0.1", Settings.Default.VconsolePort);
            stream = client.GetStream();
            Connect();
        }
        */

        public void Disconnect()
        {
            lock (sync)
            {
                if (!killed)
                {
                    killed = true;
                    if (stream != null)
                        stream.Close();
                    if (client != null)
                        client.Close();
                    if (watcher != null)
                        watcher.SetWorking(false);
                }
            }
        }

        public void WriteRaw(byte[] data)
        {
            lock (sync)
            {
                if (stream != null && !killed)
                    stream.Write(data);
            }
        }

        public void WriteWindowFocus(bool focused = true)
        {
            byte[] completeData = VConsoleFraming.EncodeWindowFocus(focused, Settings.Default.VconsoleProtocol);
            lock (sync)
            {
                if (stream == null)
                    return;
                if (!killed)
                    stream.Write(completeData);
                else
                    commandQueue.Add(completeData);
            }
        }
        public void WriteCommand(string command, bool urgent = false)
        {
            // Longer commands don't fit in a packet's 16-bit length (B4).
            if (command.Length > VConsoleFraming.MaxCommandLength)
                return;
            byte[] completeData = VConsoleFraming.EncodeCommand(command, Settings.Default.VconsoleProtocol);
            lock (sync)
            {
                if (stream == null)
                    return;
                if (!killed)
                    stream.Write(completeData);
                else if (urgent)
                    commandQueue.Add(completeData);
            }
        }
    }
}
