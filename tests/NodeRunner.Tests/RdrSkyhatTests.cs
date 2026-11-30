using System.Numerics;
using System.Text;
using NodeRunner.Data.Native.Rdr;

namespace NodeRunner.Tests;

public class RdrSkyhatTests
{
    private const string Xml = """
        <?xml version="1.0" encoding="UTF-8"?>
        <rmwSkydome>
          <SunsetColorKF><KFData><Channels value="4"/><Keys value="2"/><KeyData content="float_array">
            6.0 0.2 0.1 0.0 0.0
            18.0 1.0 0.5 0.2 1.0
          </KeyData></KFData></SunsetColorKF>
          <TODLight>
            <Name>TODSun</Name>
            <KeyColor><KFData><Channels value="2"/><Keys value="1"/><KeyData content="float_array">12.0 0.5 2.0</KeyData></KFData></KeyColor>
          </TODLight>
        </rmwSkydome>
        """;

    [Fact]
    public void Read_SamplesTheCurvesBetweenTheirKeys()
    {
        var skyhat = RdrSkyhat.Read(new MemoryStream(Encoding.UTF8.GetBytes(Xml)));

        Assert.Equal(new Vector4(0.6f, 0.3f, 0.1f, 0.5f), skyhat.Sample("SunsetColorKF", 12f)!.Value);
        // Before the first key and after the last one: their values.
        Assert.Equal(new Vector4(0.2f, 0.1f, 0f, 0f), skyhat.Sample("SunsetColorKF", 2f)!.Value);
        Assert.Equal(new Vector4(1f, 0.5f, 0.2f, 1f), skyhat.Sample("SunsetColorKF", 23f)!.Value);
        // Nested curves by their path; two values per key.
        Assert.Equal(new Vector4(0.5f, 2f, 0f, 0f), skyhat.Sample("TODLight/KeyColor", 0f)!.Value);
        Assert.Null(skyhat.Sample("FillLights/SkyColor", 12f));
    }
}
