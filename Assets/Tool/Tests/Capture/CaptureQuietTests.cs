using System;
using System.Collections;
using System.Collections.Generic;
using NUnit.Framework;
using PurrNet.Services.Capture;

public class CaptureQuietTests
{
    readonly List<string> _log = new List<string>();

    [SetUp]
    public void SetUp() => _log.Clear();

    static List<object> Drain(IEnumerator routine)
    {
        var yielded = new List<object>();
        for (int steps = 0; routine.MoveNext(); steps++)
        {
            Assert.That(steps, Is.LessThan(100));
            yielded.Add(routine.Current);
        }
        return yielded;
    }

    IEnumerator Inner(bool fail)
    {
        try
        {
            yield return "inner";
            if (fail)
                throw new InvalidOperationException("boom");
            yield return "inner again";
        }
        finally
        {
            _log.Add("inner finally");
        }
    }

    IEnumerator Outer(bool fail)
    {
        try
        {
            yield return "outer";
            yield return Inner(fail);
            _log.Add("outer went on");
        }
        finally
        {
            _log.Add("outer finally");
        }
    }

    [Test]
    public void ARoutineThatEndsYieldsWhatItAndItsNestedRoutinesYield()
    {
        Exception failed = null;
        var yielded = Drain(CaptureQuiet.Run(Outer(false), e => failed = e));

        Assert.That(yielded, Is.EqualTo(new object[] { "outer", "inner", "inner again" }));
        Assert.That(failed, Is.Null);
        Assert.That(_log, Is.EqualTo(new[] { "inner finally", "outer went on", "outer finally" }));
    }

    [Test]
    public void ANestedRoutineThatThrowsEndsAllOfThemQuietly()
    {
        Exception failed = null;
        var yielded = Drain(CaptureQuiet.Run(Outer(true), e => failed = e));

        Assert.That(yielded, Is.EqualTo(new object[] { "outer", "inner" }));
        Assert.That(failed, Is.InstanceOf<InvalidOperationException>());
        Assert.That(_log, Is.EqualTo(new[] { "inner finally", "outer finally" }));
    }

    [Test]
    public void AHandlerThatThrowsIsQuietToo()
    {
        Assert.DoesNotThrow(() => Drain(CaptureQuiet.Run(Outer(true), e => throw new Exception("handler"))));
        Assert.DoesNotThrow(() => Drain(CaptureQuiet.Run(Outer(true))));
    }
}
