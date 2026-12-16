using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;

if (!OperatingSystem.IsLinux() || Environment.Version.ToString() != args[1])
    throw new InvalidOperationException("Expected the Linux candidate runtime.");
string framework = Path.GetFullPath(args[0]);
Assembly sockets = typeof(Socket).Assembly;
if (sockets.Location != Path.Combine(framework, "System.Net.Sockets.dll") ||
    typeof(object).Assembly.Location != Path.Combine(framework, "System.Private.CoreLib.dll"))
    throw new InvalidOperationException("Sockets or CoreLib came from another runtime.");
if (sockets.GetType("System.Net.Sockets.SocketAsyncContext") == null ||
    typeof(SocketAsyncEventArgs).GetField("_sendPacketsState", BindingFlags.Instance | BindingFlags.NonPublic) != null)
    throw new InvalidOperationException("Unexpected Unix/Windows sockets implementation.");
using Socket listener = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
listener.Listen(1);
using Socket sender = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
await sender.ConnectAsync(listener.LocalEndPoint!);
using Socket receiver = await listener.AcceptAsync();
byte[] received = new byte[1];
if (await sender.SendAsync(new byte[]{42}, SocketFlags.None) != 1 ||
    await receiver.ReceiveAsync(received, SocketFlags.None) != 1 || received[0] != 42)
    throw new InvalidOperationException("Local socket round trip failed.");
Console.WriteLine($"Verified ordinary Unix send and Windows-only send-packet state absence in {sockets.Location}");
