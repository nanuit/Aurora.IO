using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NLog;
using ServiceStack.Text;

namespace Aurora.IO.NamedPipe
{
    public class Server<T>
    {
        #region Events                                
        public delegate void ClientMessageReceivedHandler(T message);
        public event ClientMessageReceivedHandler? ClientMessageReceived;
        private void OnClientMessageReceived(T message)
        {
            m_Log.Debug($"** Event: {message}");
            ClientMessageReceived?.Invoke(message);
        }
        #endregion
        #region Properties

        /// <summary>
        /// true as long as this server is waiting for or processing messages
        /// </summary>
        public bool IsRunning => m_Worker != null && !m_Worker.IsCompleted;
        #endregion

        #region Private Members

        private Logger m_Log = LogManager.GetLogger("IpcServer");
        private string m_PipeName;
        private static readonly TimeSpan m_StopTimeout = TimeSpan.FromSeconds(5);
        private readonly object m_Lock = new object();
        private CancellationTokenSource? m_StopSource;
        private Task? m_Worker;
        #endregion                                    
        public Server(string pipeName)
        {
            m_Log.Warn($">> Server ctor");
            m_PipeName = pipeName;
            m_Log.Warn($"<< Server ctor");
        }

        /// <summary>
        /// start listening for client messages
        /// </summary>
        /// <returns>true if the server has been started, false if it is already running or the pipe is in use</returns>
        public bool Start()
        {
            bool retVal = false;
            try
            {
                m_Log.Warn($">> Start");
                lock (m_Lock)
                {
                    if (!IsRunning)
                    {
                        NamedPipeServerStream server = CreatePipe();
                        CancellationTokenSource stopSource = new CancellationTokenSource();
                        m_StopSource = stopSource;
                        m_Worker = Task.Run(() => Worker(server, stopSource.Token));
                        retVal = true;
                    }
                }
            }
            catch (IOException ioEx)
            {
                m_Log.Debug($"** IOExcp must likely already running {ioEx}");
            }
            catch (Exception ex)
            {
                m_Log.Debug($"** Start error {ex}");
            }
            finally
            {
                m_Log.Warn($"<< Start {retVal}");
            }
            return (retVal);
        }

        /// <summary>
        /// stop listening and release the pipe. The server can be started again afterwards
        /// </summary>
        /// <returns>true if the server has stopped, false if a message is still being processed.
        /// In this case, e.g. if called from the message handler, the server ends as soon as the handler returns</returns>
        public bool Stop()
        {
            bool retVal = false;
            try
            {
                m_Log.Warn($">> Stop");
                Task? worker;
                lock (m_Lock)
                {
                    worker = m_Worker;
                    m_StopSource?.Cancel();
                }
                // the worker can not wait for itself
                if (worker == null)
                    retVal = true;
                else if (Task.CurrentId != worker.Id)
                    retVal = worker.Wait(m_StopTimeout);
            }
            finally
            {
                m_Log.Warn($"<< Stop {retVal}");
            }
            return (retVal);
        }

        private NamedPipeServerStream CreatePipe()
        {
            //TODO: Plattformindependend solution
            // asynchronous is needed to end waiting operations by closing the pipe
            return (new NamedPipeServerStream(m_PipeName, PipeDirection.In, 1, PipeTransmissionMode.Message, PipeOptions.Asynchronous));
        }

        /// <summary>
        /// read one complete message, regardless of its length
        /// </summary>
        /// <returns>the message or an empty string if the client disconnected without sending a complete message</returns>
        private string ReadMessage(NamedPipeServerStream server)
        {
            using (MemoryStream message = new MemoryStream())
            {
                byte[] buffer = new byte[1024];
                do
                {
                    m_Log.Warn($">> Read Stream");
                    int readCount = server.ReadAsync(buffer, 0, buffer.Length).GetAwaiter().GetResult();
                    if (readCount == 0)
                        return (string.Empty);
                    message.Write(buffer, 0, readCount);
                } while (!server.IsMessageComplete);

                // decode at once, a block may end within a multi byte character
                string retVal = Encoding.UTF8.GetString(message.ToArray());
                m_Log.Debug($"** Client message {message.Length} long -> {retVal}#");
                return (retVal);
            }
        }

        private void Worker(NamedPipeServerStream? server, CancellationToken stopToken)
        {
            bool toRun = true;
            try
            {
                m_Log.Warn($">> Worker");
                do
                {
                    try
                    {
                        if (server == null)
                            server = CreatePipe();
                        NamedPipeServerStream pipe = server;
                        string clientMessage;
                        // Closing the pipe reliably ends waiting operations. On .NET Framework a cancellation
                        // gets lost if it is requested while the operation is being started.
                        using (stopToken.Register(() => pipe.Dispose()))
                        {
                            m_Log.Warn($">> Waiting for Connection");
                            pipe.WaitForConnectionAsync().GetAwaiter().GetResult();
                            m_Log.Warn($"<< Waiting for Connection");
                            clientMessage = ReadMessage(pipe);
                        }
                        if (clientMessage.Length > 0)
                        {
                            var clientData = JsonSerializer.DeserializeFromString<T>(clientMessage);
                            m_Log.Debug($"** Client data: {clientData}");
                            if (!object.Equals(clientData, default(T)))
                                OnClientMessageReceived(clientData);
                        }

                        server.Dispose();
                        server = null;
                    }
                    catch (Exception) when (stopToken.IsCancellationRequested)
                    {
                        m_Log.Debug($"** Worker stopped");
                    }
                    catch (Exception ex)
                    {
                        m_Log.Warn($"** Exception {ex}");
                        toRun = false;
                    }
                } while (toRun && !stopToken.IsCancellationRequested);
            }
            catch (Exception ex)
            {
                m_Log.Warn($"** Worker abort exception {ex}");
            }
            finally
            {
                server?.Dispose();
                m_Log.Warn($"<< Worker");
            }

        }
    }
}
