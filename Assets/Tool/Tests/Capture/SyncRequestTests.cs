using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using NUnit.Framework;
using PurrNet.Services.Editor.Capture;

public class SyncRequestTests
{
    sealed class Received
    {
        public string method, path, body, authorization, contentType, transferEncoding;
        public long contentLength, bodyBytes;
    }

    HttpListener _listener;
    Thread _thread;
    string _url;
    string _file;
    int _answerCode;
    string _answerText;
    int _delayMs;
    int _readChunk;
    int _readPauseMs;
    long _stopReadingAfter;
    volatile bool _closing;
    readonly List<Received> _received = new List<Received>();

    [SetUp]
    public void SetUp()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        _url = "http://127.0.0.1:" + port + "/";
        _answerCode = 200;
        _answerText = "{}";
        _delayMs = 0;
        _readChunk = 0;
        _readPauseMs = 0;
        _stopReadingAfter = -1;
        _closing = false;
        _received.Clear();
        _listener = new HttpListener();
        _listener.Prefixes.Add(_url);
        _listener.Start();
        _thread = new Thread(Serve) { IsBackground = true };
        _thread.Start();
    }

    [TearDown]
    public void TearDown()
    {
        _closing = true;
        try
        {
            _listener.Close();
        }
        catch (Exception)
        {
        }
        _thread.Join(2000);
        if (_file != null && File.Exists(_file))
            File.Delete(_file);
        _file = null;
    }

    void Serve()
    {
        while (true)
        {
            HttpListenerContext context;
            try
            {
                context = _listener.GetContext();
            }
            catch (Exception)
            {
                return;
            }
            try
            {
                var request = context.Request;
                var received = new Received
                {
                    method = request.HttpMethod, path = request.Url.AbsolutePath,
                    authorization = request.Headers["Authorization"], contentType = request.ContentType,
                    transferEncoding = request.Headers["Transfer-Encoding"], contentLength = request.ContentLength64
                };
                if (_readChunk > 0)
                {
                    var buffer = new byte[_readChunk];
                    int read;
                    while (!_closing && (read = request.InputStream.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        received.bodyBytes += read;
                        while (!_closing && _stopReadingAfter >= 0 && received.bodyBytes >= _stopReadingAfter)
                            Thread.Sleep(20);
                        Thread.Sleep(_readPauseMs);
                    }
                }
                else
                {
                    using (var reader = new StreamReader(request.InputStream, Encoding.UTF8))
                        received.body = reader.ReadToEnd();
                }
                lock (_received)
                    _received.Add(received);
                if (_delayMs > 0)
                    Thread.Sleep(_delayMs);
                byte[] answer = Encoding.UTF8.GetBytes(_answerText);
                context.Response.StatusCode = _answerCode;
                context.Response.ContentLength64 = answer.Length;
                context.Response.OutputStream.Write(answer, 0, answer.Length);
                context.Response.Close();
            }
            catch (Exception)
            {
            }
        }
    }

    static void Finish(SyncRequest request, int withinMs = 10000)
    {
        var watch = Stopwatch.StartNew();
        while (!request.isDone && watch.ElapsedMilliseconds < withinMs)
            Thread.Sleep(5);
        Assert.That(request.isDone, "the request did not end within " + withinMs + " ms");
    }

    Received Only()
    {
        lock (_received)
        {
            Assert.That(_received.Count, Is.EqualTo(1));
            return _received[0];
        }
    }

    [Test]
    public void PostSendsJsonWithTheKey()
    {
        _answerCode = 201;
        _answerText = "{\"ok\":true}";
        var request = SyncRequest.Post(_url + "builds", "the-key", "{\"build\":\"é\"}", 5000);
        Finish(request);

        Assert.That(request.code, Is.EqualTo(201));
        Assert.That(request.text, Is.EqualTo("{\"ok\":true}"));
        var received = Only();
        Assert.That(received.method, Is.EqualTo("POST"));
        Assert.That(received.path, Is.EqualTo("/builds"));
        Assert.That(received.authorization, Is.EqualTo("Bearer the-key"));
        Assert.That(received.contentType, Does.StartWith("application/json"));
        Assert.That(received.body, Is.EqualTo("{\"build\":\"é\"}"));
    }

    [Test]
    public void GetSendsTheKey()
    {
        _answerText = "{\"capture\":true}";
        var request = SyncRequest.Get(_url + "data-sharing", "the-key", 5000);
        Finish(request);

        Assert.That(request.code, Is.EqualTo(200));
        Assert.That(request.text, Is.EqualTo("{\"capture\":true}"));
        Assert.That(Only().method, Is.EqualTo("GET"));
        Assert.That(Only().authorization, Is.EqualTo("Bearer the-key"));
    }

    [Test]
    public void PutSendsTheFileWithItsLengthAndNoKey()
    {
        _file = Path.Combine(Path.GetTempPath(), "purr-sync-request-" + Guid.NewGuid().ToString("N"));
        string content = new string('x', 70000);
        File.WriteAllText(_file, content);
        var request = SyncRequest.Put(_url + "blob", _file, "application/gzip", 5000, 5000);
        Finish(request);

        Assert.That(request.code, Is.EqualTo(200));
        var received = Only();
        Assert.That(received.method, Is.EqualTo("PUT"));
        Assert.That(received.contentType, Is.EqualTo("application/gzip"));
        Assert.That(received.contentLength, Is.EqualTo(70000));
        Assert.That(received.transferEncoding, Is.Null);
        Assert.That(received.authorization, Is.Null);
        Assert.That(received.body, Is.EqualTo(content));
        File.Delete(_file);
    }

    [Test]
    public void PutSendsAFileWithALongPath()
    {
        string top = Path.Combine(Path.GetTempPath(), "purr-sync-request-" + Guid.NewGuid().ToString("N"));
        string folder = LongPath.Of(Path.Combine(top, new string('a', 100), new string('b', 100)));
        try
        {
            Directory.CreateDirectory(folder);
            string file = Path.Combine(folder, new string('c', 64));
            File.WriteAllText(file, "content");
            var request = SyncRequest.Put(_url + "blob", file, "application/gzip", 5000, 5000);
            Finish(request);

            Assert.That(request.code, Is.EqualTo(200));
            Assert.That(Only().body, Is.EqualTo("content"));
        }
        finally
        {
            string parent = Path.GetDirectoryName(folder);
            if (Directory.Exists(parent))
                Directory.Delete(parent, true);
            if (Directory.Exists(top))
                Directory.Delete(top, true);
        }
    }

    [Test]
    public void ARefusalKeepsItsCodeAndText()
    {
        _answerCode = 403;
        _answerText = "{\"reason\":\"quota_exceeded\"}";
        var request = SyncRequest.Post(_url, "k", "{}", 5000);
        Finish(request);

        Assert.That(request.code, Is.EqualTo(403));
        Assert.That(request.text, Does.Contain("quota_exceeded"));
    }

    [Test]
    public void NobodyListeningIsCodeZero()
    {
        _listener.Close();
        var request = SyncRequest.Post(_url, "k", "{}", 5000);
        Finish(request);

        Assert.That(request.code, Is.EqualTo(0));
        Assert.That(request.text, Is.Null);
    }

    [Test]
    public void AnAnswerThatTakesTooLongIsCodeZero()
    {
        _delayMs = 3000;
        var request = SyncRequest.Post(_url, "k", "{}", 300);
        Finish(request, 2500);

        Assert.That(request.code, Is.EqualTo(0));
    }

    [Test]
    public void AbortEndsTheRequest()
    {
        _delayMs = 3000;
        var request = SyncRequest.Post(_url, "k", "{}", 30000);
        Thread.Sleep(100);
        request.Abort();
        Finish(request, 2500);

        Assert.That(request.code, Is.EqualTo(0));
    }

    string BigFile(int megabytes)
    {
        _file = Path.Combine(Path.GetTempPath(), "purr-sync-request-" + Guid.NewGuid().ToString("N"));
        var block = new byte[1024 * 1024];
        new System.Random(7).NextBytes(block);
        using (var file = File.Create(_file))
        {
            for (int i = 0; i < megabytes; i++)
                file.Write(block, 0, block.Length);
        }
        return _file;
    }

    [Test]
    public void ASlowUploadIsNotGivenUpWhileItMoves()
    {
        _readChunk = 512 * 1024;
        _readPauseMs = 100;
        long before = SyncRequest.moved;
        var request = SyncRequest.Put(_url + "blob", BigFile(24), "application/gzip", 2500, 2500);
        var watch = Stopwatch.StartNew();
        Finish(request, 60000);

        Assert.That(request.code, Is.EqualTo(200), request.error);
        Assert.That(request.stalled, Is.False);
        Assert.That(watch.ElapsedMilliseconds, Is.GreaterThan(3500), "the upload has to outlast the quiet limit for this test to mean anything");
        Assert.That(Only().bodyBytes, Is.EqualTo(24L * 1024 * 1024));
        Assert.That(request.sent, Is.GreaterThanOrEqualTo(24L * 1024 * 1024));
        Assert.That(SyncRequest.moved - before, Is.GreaterThanOrEqualTo(24L * 1024 * 1024));
    }

    [Test]
    public void AnUploadThatStopsMovingIsGivenUp()
    {
        _readChunk = 64 * 1024;
        _stopReadingAfter = 256 * 1024;
        var request = SyncRequest.Put(_url + "blob", BigFile(24), "application/gzip", 700, 30000);
        Finish(request, 15000);

        Assert.That(request.code, Is.EqualTo(0));
        Assert.That(request.stalled, Is.True);
        Assert.That(request.error, Does.StartWith("nothing moved"));
        Assert.That(request.sent, Is.LessThan(24L * 1024 * 1024));
    }

    [Test]
    public void TheAnswerToASentFileIsWaitedForLongerThanAStandstill()
    {
        _delayMs = 1500;
        var request = SyncRequest.Put(_url + "blob", BigFile(1), "application/gzip", 300, 20000);
        Finish(request, 15000);

        Assert.That(request.code, Is.EqualTo(200), request.error);
        Assert.That(request.stalled, Is.False);
    }

    [Test]
    public void AnAnswerToASentFileThatNeverComesIsGivenUp()
    {
        _delayMs = 3000;
        var request = SyncRequest.Put(_url + "blob", BigFile(1), "application/gzip", 20000, 700);
        Finish(request, 5000);

        Assert.That(request.code, Is.EqualTo(0));
        Assert.That(request.stalled, Is.True);
        Assert.That(request.error, Does.StartWith("no answer"));
    }

    [Test]
    public void AFailureSaysWhatItWasWithoutTheAddress()
    {
        _listener.Close();
        var request = SyncRequest.Post(_url + "builds?signature=secret", "k", "{}", 5000);
        Finish(request);

        Assert.That(request.code, Is.EqualTo(0));
        Assert.That(request.error, Is.Not.Null.And.Not.Empty);
        Assert.That(request.error, Does.Not.Contain("secret"));
        Assert.That(request.stalled, Is.False);
    }

    [Test]
    public void AFileThatIsNotThereIsCodeZero()
    {
        var request = SyncRequest.Put(_url + "blob", Path.Combine(Path.GetTempPath(), "purr-sync-request-missing"), "application/gzip", 5000, 5000);
        Finish(request);

        Assert.That(request.code, Is.EqualTo(0));
    }
}
