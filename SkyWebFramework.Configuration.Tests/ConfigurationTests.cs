using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SkyWebFramework.Configuration;

namespace SkyWebFramework.Configuration.Tests;

public class ConfigurationTests
{
    private class SampleSettings
    {
        [Required]
        public string AppName { get; set; } = string.Empty;

        [Range(1, 100)]
        public int MaxRetries { get; set; }
    }

    [Fact]
    public void KeyValueExtensions_ReturnExpectedValues()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AppName"] = "SkyWeb",
                ["Port"] = "8080",
                ["FeatureEnabled"] = "true"
            })
            .Build();

        Assert.Equal("SkyWeb", config.GetRequiredValue<string>("AppName"));
        Assert.Equal(8080, config.GetValueOrDefault("Port", 3000));
        Assert.Equal(3000, config.GetValueOrDefault("MissingPort", 3000));
        Assert.True(config.GetBool("FeatureEnabled"));
    }

    [Fact]
    public void AddEasyConfig_BindsAndValidatesSettings()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SampleSettings:AppName"] = "SkyWebApp",
                ["SampleSettings:MaxRetries"] = "5"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddEasyConfig<SampleSettings>(config);

        var provider = services.BuildServiceProvider();
        var settings = provider.GetRequiredService<SampleSettings>();

        Assert.Equal("SkyWebApp", settings.AppName);
        Assert.Equal(5, settings.MaxRetries);
    }
}
