using AmpTray.Gpu;
using Xunit;

namespace AmpTray.Tests;

public class NvmlTests
{
    [Fact]
    public void Memory_temperature_field_id_matches_nvml_h()
    {
        // nvml.h: #define NVML_FI_DEV_MEMORY_TEMP 82
        Assert.Equal(82u, Nvml.FieldMemoryTemp);
    }
}
