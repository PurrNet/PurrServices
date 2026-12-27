using NUnit.Framework;
using PurrNet.Services.Capture;
using UnityEngine.Scripting;

public class CaptureLinkTests
{
    [Test]
    public void CodeStrippingKeepsTheCaptureAssembly()
    {
        Assert.IsTrue(typeof(RelayCapture).Assembly.IsDefined(typeof(AlwaysLinkAssemblyAttribute), false));
    }
}
