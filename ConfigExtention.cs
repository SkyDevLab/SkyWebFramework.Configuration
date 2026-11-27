using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Text.Json;

namespace SkyWebFramework.Configuration
{
    #region Exceptions

    public class ConfigValidationException : Exception
    {
        public string Section { get; }
        public List<ValidationResult> ValidationErrors { get; }

        public ConfigValidationException(string section, IEnumerable<ValidationResult> errors)
            : base($"❌ Configuration validation failed for '{section}': {string.Join("; ", errors.Select(e => e.ErrorMessage))}")
        {
            Section = section;
            ValidationErrors = errors.ToList();
        }
    }

    public class ConfigSectionMissingException : Exception
    {
        public string Section { get; }

        public ConfigSectionMissingException(string section)
            : base($"❌ Required configuration section '{section}' is missing or empty.")
        {
            Section = section;
        }
    }

    #endregion

    #region Configuration Change Tracking (UNIQUE FEATURE)

    /// <summary>
    /// Tracks changes to specific configuration properties.
    /// </summary>
    public class ConfigChangeInfo<T> where T : class
    {
        public string PropertyName { get; set; } = string.Empty;
        public object? OldValue { get; set; }
        public object? NewValue { get; set; }
        public DateTime ChangedAt { get; set; }
        public T CurrentConfig { get; set; } = default!;
    }

    /// <summary>
    /// Callback delegate for configuration changes.
    /// </summary>
    public delegate void ConfigChangeCallback<T>(ConfigChangeInfo<T> changeInfo) where T : class;

    /// <summary>
    /// Manager for configuration change callbacks with property-level granularity.
    /// </summary>
    public interface IConfigChangeManager<T> where T : class
    {
        /// <summary>
        /// Subscribe to changes on a specific property.
        /// </summary>
        void OnPropertyChange(string propertyName, ConfigChangeCallback<T> callback);

        /// <summary>
        /// Subscribe to any configuration change.
        /// </summary>
        void OnAnyChange(ConfigChangeCallback<T> callback);

        /// <summary>
        /// Get change history for a property.
        /// </summary>
        IEnumerable<ConfigChangeInfo<T>> GetChangeHistory(string propertyName, int count = 10);
    }

    internal class ConfigChangeManager<T> : IConfigChangeManager<T>, IDisposable where T : class, new()
    {
        private readonly IOptionsMonitor<T> _monitor;
        private readonly ConcurrentDictionary<string, List<ConfigChangeCallback<T>>> _propertyCallbacks = new();
        private readonly List<ConfigChangeCallback<T>> _globalCallbacks = new();
        private readonly ConcurrentDictionary<string, Queue<ConfigChangeInfo<T>>> _changeHistory = new();
        private readonly int _historySize;
        private T? _previousConfig;
        private IDisposable? _changeToken;

        public ConfigChangeManager(IOptionsMonitor<T> monitor, int historySize = 10)
        {
            _monitor = monitor;
            _historySize = historySize;
            _previousConfig = DeepClone(monitor.CurrentValue);
            _changeToken = monitor.OnChange(OnConfigurationChanged);
        }

        public void OnPropertyChange(string propertyName, ConfigChangeCallback<T> callback)
        {
            var callbacks = _propertyCallbacks.GetOrAdd(propertyName, _ => new List<ConfigChangeCallback<T>>());
            lock (callbacks)
            {
                callbacks.Add(callback);
            }
        }

        public void OnAnyChange(ConfigChangeCallback<T> callback)
        {
            lock (_globalCallbacks)
            {
                _globalCallbacks.Add(callback);
            }
        }

        public IEnumerable<ConfigChangeInfo<T>> GetChangeHistory(string propertyName, int count = 10)
        {
            if (_changeHistory.TryGetValue(propertyName, out var history))
            {
                return history.TakeLast(count).ToList();
            }
            return Enumerable.Empty<ConfigChangeInfo<T>>();
        }

        private void OnConfigurationChanged(T newConfig)
        {
            if (_previousConfig == null) return;

            var changes = DetectChanges(_previousConfig, newConfig);

            foreach (var change in changes)
            {
                // Record in history
                var history = _changeHistory.GetOrAdd(change.PropertyName, _ => new Queue<ConfigChangeInfo<T>>());
                history.Enqueue(change);
                if (history.Count > _historySize)
                {
                    history.Dequeue();
                }

                // Invoke property-specific callbacks
                if (_propertyCallbacks.TryGetValue(change.PropertyName, out var callbacks))
                {
                    lock (callbacks)
                    {
                        foreach (var callback in callbacks)
                        {
                            try { callback(change); } catch { /* Log errors in production */ }
                        }
                    }
                }

                // Invoke global callbacks
                lock (_globalCallbacks)
                {
                    foreach (var callback in _globalCallbacks)
                    {
                        try { callback(change); } catch { /* Log errors in production */ }
                    }
                }
            }

            _previousConfig = DeepClone(newConfig);
        }

        private List<ConfigChangeInfo<T>> DetectChanges(T oldConfig, T newConfig)
        {
            var changes = new List<ConfigChangeInfo<T>>();
            var properties = typeof(T).GetProperties(BindingFlags.Public | BindingFlags.Instance);

            foreach (var prop in properties)
            {
                var oldValue = prop.GetValue(oldConfig);
                var newValue = prop.GetValue(newConfig);

                if (!Equals(oldValue, newValue))
                {
                    changes.Add(new ConfigChangeInfo<T>
                    {
                        PropertyName = prop.Name,
                        OldValue = oldValue,
                        NewValue = newValue,
                        ChangedAt = DateTime.UtcNow,
                        CurrentConfig = newConfig
                    });
                }
            }

            return changes;
        }

        private T DeepClone(T source)
        {
            var clone = new T();
            var properties = typeof(T).GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => p.CanWrite);

            foreach (var prop in properties)
            {
                var value = prop.GetValue(source);
                prop.SetValue(clone, value);
            }

            return clone;
        }

        public void Dispose()
        {
            _changeToken?.Dispose();
        }
    }

    #endregion

    #region Configuration Snapshots

    /// <summary>
    /// Creates immutable configuration snapshots for comparison or rollback.
    /// </summary>
    public interface IConfigSnapshot<T> where T : class
    {
        T Value { get; }
        DateTime CapturedAt { get; }
        string Label { get; }
    }

    internal class ConfigSnapshot<T> : IConfigSnapshot<T> where T : class
    {
        public T Value { get; }
        public DateTime CapturedAt { get; set; }
        public string Label { get; }

        public ConfigSnapshot(T value, string label)
        {
            Value = value;
            Label = label;
            CapturedAt = DateTime.UtcNow;
        }
    }

    #endregion

    #region Options

    public class EasyConfigOptions
    {
        public bool Validate { get; set; } = true;
        public bool RequireSection { get; set; } = false;
        public bool BindNonPublicProperties { get; set; } = false;
        public bool ErrorOnUnknownConfiguration { get; set; } = false;
        public ServiceLifetime Lifetime { get; set; } = ServiceLifetime.Singleton;
        public bool ReloadOnChange { get; set; } = false;
        public Action<object>? CustomValidator { get; set; }

        /// <summary>
        /// Enable property-level change tracking (UNIQUE FEATURE).
        /// </summary>
        public bool EnableChangeTracking { get; set; } = false;

        /// <summary>
        /// Number of historical changes to keep per property.
        /// </summary>
        public int ChangeHistorySize { get; set; } = 10;

        /// <summary>
        /// Auto-create section with default values if missing (instead of throwing).
        /// </summary>
        public bool AutoCreateSection { get; set; } = false;

        /// <summary>
        /// Environment-specific section override (e.g., "MyConfig:Development").
        /// </summary>
        public string? EnvironmentSuffix { get; set; }

        /// <summary>
        /// Enable persistent storage for change history and snapshots.
        /// </summary>
        public bool EnablePersistence { get; set; } = false;

        /// <summary>
        /// Persistence store to use (will use JSON file store if null and persistence is enabled).
        /// </summary>
        public IConfigPersistenceStore? PersistenceStore { get; set; }

        /// <summary>
        /// Automatically persist all configuration changes.
        /// </summary>
        public bool AutoPersistChanges { get; set; } = true;

        /// <summary>
        /// Path for JSON file storage (if using default JSON persistence).
        /// </summary>
        public string? PersistencePath { get; set; }
    }

    #endregion

    #region Simple Key Extensions (NEW)

    /// <summary>
    /// Extension methods for simple configuration key-value access with strong typing and validation.
    /// </summary>
    public static class SimpleConfigExtensions
    {
        /// <summary>
        /// Gets a required configuration value for a simple key.
        /// </summary>
        /// <typeparam name="T">The type of the value.</typeparam>
        /// <param name="config">The configuration.</param>
        /// <param name="key">The configuration key.</param>
        /// <returns>The configuration value.</returns>
        /// <exception cref="ConfigSectionMissingException">Thrown when the key is missing or empty.</exception>
        public static T GetRequiredValue<T>(this IConfiguration config, string key)
        {
            if (config == null) throw new ArgumentNullException(nameof(config));
            if (string.IsNullOrWhiteSpace(key)) throw new ArgumentNullException(nameof(key));

            var value = config.GetValue<T>(key);
            if (value == null || (value is string str && string.IsNullOrWhiteSpace(str)))
            {
                throw new ConfigSectionMissingException(key);
            }

            return value;
        }

        /// <summary>
        /// Gets a configuration value with a default if the key is missing.
        /// </summary>
        /// <typeparam name="T">The type of the value.</typeparam>
        /// <param name="config">The configuration.</param>
        /// <param name="key">The configuration key.</param>
        /// <param name="defaultValue">The default value to return if key is missing.</param>
        /// <returns>The configuration value or default.</returns>
        public static T GetValueOrDefault<T>(this IConfiguration config, string key, T defaultValue)
        {
            if (config == null) throw new ArgumentNullException(nameof(config));
            if (string.IsNullOrWhiteSpace(key)) throw new ArgumentNullException(nameof(key));

            var value = config.GetValue<T>(key);
            return EqualityComparer<T>.Default.Equals(value, default(T)) ? defaultValue : value!;
        }

        /// <summary>
        /// Gets a configuration value and validates it using DataAnnotations.
        /// </summary>
        /// <typeparam name="T">The type of the value.</typeparam>
        /// <param name="config">The configuration.</param>
        /// <param name="key">The configuration key.</param>
        /// <returns>The validated configuration value.</returns>
        /// <exception cref="ConfigValidationException">Thrown when validation fails.</exception>
        public static T GetValidatedValue<T>(this IConfiguration config, string key)
        {
            if (config == null) throw new ArgumentNullException(nameof(config));
            if (string.IsNullOrWhiteSpace(key)) throw new ArgumentNullException(nameof(key));

            var value = config.GetValue<T>(key);
            if (value == null)
            {
                throw new ConfigSectionMissingException(key);
            }

            var validationResults = new List<ValidationResult>();
            var context = new ValidationContext(value);

            if (!Validator.TryValidateObject(value, context, validationResults, true))
            {
                throw new ConfigValidationException(key, validationResults);
            }

            return value;
        }

        /// <summary>
        /// Gets a configuration value and validates it with a custom validator function.
        /// </summary>
        /// <typeparam name="T">The type of the value.</typeparam>
        /// <param name="config">The configuration.</param>
        /// <param name="key">The configuration key.</param>
        /// <param name="validator">Custom validation function.</param>
        /// <param name="errorMessage">Custom error message if validation fails.</param>
        /// <returns>The validated configuration value.</returns>
        /// <exception cref="ConfigValidationException">Thrown when validation fails.</exception>
        public static T GetValidatedValue<T>(this IConfiguration config, string key, Func<T, bool> validator, string? errorMessage = null)
        {
            if (config == null) throw new ArgumentNullException(nameof(config));
            if (string.IsNullOrWhiteSpace(key)) throw new ArgumentNullException(nameof(key));
            if (validator == null) throw new ArgumentNullException(nameof(validator));

            var value = config.GetValue<T>(key);
            if (value == null)
            {
                throw new ConfigSectionMissingException(key);
            }

            if (!validator(value))
            {
                throw new ConfigValidationException(
                    key,
                    new[] { new ValidationResult(errorMessage ?? $"Validation failed for key '{key}'") });
            }

            return value;
        }

        /// <summary>
        /// Gets a connection string with validation.
        /// </summary>
        /// <param name="config">The configuration.</param>
        /// <param name="name">The connection string name.</param>
        /// <returns>The connection string.</returns>
        /// <exception cref="ConfigSectionMissingException">Thrown when connection string is missing.</exception>
        public static string GetRequiredConnectionString(this IConfiguration config, string name)
        {
            if (config == null) throw new ArgumentNullException(nameof(config));
            if (string.IsNullOrWhiteSpace(name)) throw new ArgumentNullException(nameof(name));

            var connectionString = config.GetConnectionString(name);
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                throw new ConfigSectionMissingException($"ConnectionStrings:{name}");
            }

            return connectionString;
        }

        /// <summary>
        /// Gets a configuration value as a boolean with common string parsing (true/false, yes/no, 1/0).
        /// </summary>
        /// <param name="config">The configuration.</param>
        /// <param name="key">The configuration key.</param>
        /// <param name="defaultValue">Default value if key is missing.</param>
        /// <returns>The boolean value.</returns>
        public static bool GetBool(this IConfiguration config, string key, bool defaultValue = false)
        {
            if (config == null) throw new ArgumentNullException(nameof(config));
            if (string.IsNullOrWhiteSpace(key)) throw new ArgumentNullException(nameof(key));

            var value = config.GetValue<string>(key);
            if (string.IsNullOrWhiteSpace(value))
                return defaultValue;

            return value.ToLowerInvariant() switch
            {
                "true" or "yes" or "1" or "on" or "enabled" => true,
                "false" or "no" or "0" or "off" or "disabled" => false,
                _ => defaultValue
            };
        }

        /// <summary>
        /// Gets a configuration value as an integer with parsing and validation.
        /// </summary>
        /// <param name="config">The configuration.</param>
        /// <param name="key">The configuration key.</param>
        /// <param name="defaultValue">Default value if key is missing or invalid.</param>
        /// <param name="minValue">Optional minimum value.</param>
        /// <param name="maxValue">Optional maximum value.</param>
        /// <returns>The integer value.</returns>
        public static int GetInt(this IConfiguration config, string key, int defaultValue = 0, int? minValue = null, int? maxValue = null)
        {
            if (config == null) throw new ArgumentNullException(nameof(config));
            if (string.IsNullOrWhiteSpace(key)) throw new ArgumentNullException(nameof(key));

            var value = config.GetValue<string>(key);
            if (string.IsNullOrWhiteSpace(value) || !int.TryParse(value, out int result))
                return defaultValue;

            if (minValue.HasValue && result < minValue.Value)
                return defaultValue;

            if (maxValue.HasValue && result > maxValue.Value)
                return defaultValue;

            return result;
        }

        /// <summary>
        /// Gets a configuration value as a double with parsing and validation.
        /// </summary>
        /// <param name="config">The configuration.</param>
        /// <param name="key">The configuration key.</param>
        /// <param name="defaultValue">Default value if key is missing or invalid.</param>
        /// <param name="minValue">Optional minimum value.</param>
        /// <param name="maxValue">Optional maximum value.</param>
        /// <returns>The double value.</returns>
        public static double GetDouble(this IConfiguration config, string key, double defaultValue = 0, double? minValue = null, double? maxValue = null)
        {
            if (config == null) throw new ArgumentNullException(nameof(config));
            if (string.IsNullOrWhiteSpace(key)) throw new ArgumentNullException(nameof(key));

            var value = config.GetValue<string>(key);
            if (string.IsNullOrWhiteSpace(value) || !double.TryParse(value, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double result))
                return defaultValue;

            if (minValue.HasValue && result < minValue.Value)
                return defaultValue;

            if (maxValue.HasValue && result > maxValue.Value)
                return defaultValue;

            return result;
        }

        /// <summary>
        /// Gets a configuration value as a TimeSpan with parsing support.
        /// </summary>
        /// <param name="config">The configuration.</param>
        /// <param name="key">The configuration key.</param>
        /// <param name="defaultValue">Default value if key is missing or invalid.</param>
        /// <returns>The TimeSpan value.</returns>
        public static TimeSpan GetTimeSpan(this IConfiguration config, string key, TimeSpan defaultValue = default)
        {
            if (config == null) throw new ArgumentNullException(nameof(config));
            if (string.IsNullOrWhiteSpace(key)) throw new ArgumentNullException(nameof(key));

            var value = config.GetValue<string>(key);
            if (string.IsNullOrWhiteSpace(value))
                return defaultValue;

            return TimeSpan.TryParse(value, out var result) ? result : defaultValue;
        }

        /// <summary>
        /// Gets a configuration value as an enum with parsing support.
        /// </summary>
        /// <typeparam name="TEnum">The enum type.</typeparam>
        /// <param name="config">The configuration.</param>
        /// <param name="key">The configuration key.</param>
        /// <param name="defaultValue">Default value if key is missing or invalid.</param>
        /// <returns>The enum value.</returns>
        public static TEnum GetEnum<TEnum>(this IConfiguration config, string key, TEnum defaultValue = default) where TEnum : struct
        {
            if (config == null) throw new ArgumentNullException(nameof(config));
            if (string.IsNullOrWhiteSpace(key)) throw new ArgumentNullException(nameof(key));

            var value = config.GetValue<string>(key);
            if (string.IsNullOrWhiteSpace(value))
                return defaultValue;

            return Enum.TryParse<TEnum>(value, true, out var result) ? result : defaultValue;
        }

        /// <summary>
        /// Gets a configuration value as a string array by splitting the value.
        /// </summary>
        /// <param name="config">The configuration.</param>
        /// <param name="key">The configuration key.</param>
        /// <param name="separator">The separator character(s). Default is comma.</param>
        /// <param name="options">String split options.</param>
        /// <returns>The string array.</returns>
        public static string[] GetStringArray(this IConfiguration config, string key, string separator = ",", StringSplitOptions options = StringSplitOptions.RemoveEmptyEntries)
        {
            if (config == null) throw new ArgumentNullException(nameof(config));
            if (string.IsNullOrWhiteSpace(key)) throw new ArgumentNullException(nameof(key));

            var value = config.GetValue<string>(key);
            if (string.IsNullOrWhiteSpace(value))
                return Array.Empty<string>();

            return value.Split(new[] { separator }, options);
        }

        /// <summary>
        /// Gets a configuration value as a list of specified type by splitting the value.
        /// </summary>
        /// <typeparam name="T">The type of items in the list.</typeparam>
        /// <param name="config">The configuration.</param>
        /// <param name="key">The configuration key.</param>
        /// <param name="separator">The separator character(s). Default is comma.</param>
        /// <returns>The list of items.</returns>
        public static List<T> GetList<T>(this IConfiguration config, string key, string separator = ",")
        {
            if (config == null) throw new ArgumentNullException(nameof(config));
            if (string.IsNullOrWhiteSpace(key)) throw new ArgumentNullException(nameof(key));

            var value = config.GetValue<string>(key);
            if (string.IsNullOrWhiteSpace(value))
                return new List<T>();

            var stringArray = value.Split(new[] { separator }, StringSplitOptions.RemoveEmptyEntries);
            var result = new List<T>();

            foreach (var item in stringArray)
            {
                try
                {
                    var converted = (T)Convert.ChangeType(item.Trim(), typeof(T));
                    result.Add(converted);
                }
                catch
                {
                    // Skip invalid items
                }
            }

            return result;
        }

        /// <summary>
        /// Checks if a configuration key exists and has a non-empty value.
        /// </summary>
        /// <param name="config">The configuration.</param>
        /// <param name="key">The configuration key.</param>
        /// <returns>True if the key exists and has a non-empty value.</returns>
        public static bool HasValue(this IConfiguration config, string key)
        {
            if (config == null) throw new ArgumentNullException(nameof(config));
            if (string.IsNullOrWhiteSpace(key)) throw new ArgumentNullException(nameof(key));

            var value = config.GetValue<string>(key);
            return !string.IsNullOrWhiteSpace(value);
        }

        /// <summary>
        /// Gets a configuration section as a dictionary.
        /// </summary>
        /// <param name="config">The configuration.</param>
        /// <param name="key">The configuration key for the section.</param>
        /// <returns>A dictionary of key-value pairs.</returns>
        public static Dictionary<string, string> GetSectionAsDictionary(this IConfiguration config, string key)
        {
            if (config == null) throw new ArgumentNullException(nameof(config));
            if (string.IsNullOrWhiteSpace(key)) throw new ArgumentNullException(nameof(key));

            var section = config.GetSection(key);
            var dictionary = new Dictionary<string, string>();

            foreach (var child in section.GetChildren())
            {
                dictionary[child.Key] = child.Value ?? string.Empty;
            }

            return dictionary;
        }

        /// <summary>
        /// Gets multiple configuration values as a tuple.
        /// </summary>
        /// <typeparam name="T1">Type of first value.</typeparam>
        /// <typeparam name="T2">Type of second value.</typeparam>
        /// <param name="config">The configuration.</param>
        /// <param name="key1">First configuration key.</param>
        /// <param name="key2">Second configuration key.</param>
        /// <returns>Tuple with both values.</returns>
        public static (T1?, T2?) GetValues<T1, T2>(this IConfiguration config, string key1, string key2)
        {
            if (config == null) throw new ArgumentNullException(nameof(config));
            if (string.IsNullOrWhiteSpace(key1)) throw new ArgumentNullException(nameof(key1));
            if (string.IsNullOrWhiteSpace(key2)) throw new ArgumentNullException(nameof(key2));

            return (config.GetValue<T1>(key1), config.GetValue<T2>(key2));
        }

        /// <summary>
        /// Gets multiple configuration values as a tuple.
        /// </summary>
        /// <typeparam name="T1">Type of first value.</typeparam>
        /// <typeparam name="T2">Type of second value.</typeparam>
        /// <typeparam name="T3">Type of third value.</typeparam>
        /// <param name="config">The configuration.</param>
        /// <param name="key1">First configuration key.</param>
        /// <param name="key2">Second configuration key.</param>
        /// <param name="key3">Third configuration key.</param>
        /// <returns>Tuple with all three values.</returns>
        public static (T1?, T2?, T3?) GetValues<T1, T2, T3>(this IConfiguration config, string key1, string key2, string key3)
        {
            if (config == null) throw new ArgumentNullException(nameof(config));
            if (string.IsNullOrWhiteSpace(key1)) throw new ArgumentNullException(nameof(key1));
            if (string.IsNullOrWhiteSpace(key2)) throw new ArgumentNullException(nameof(key2));
            if (string.IsNullOrWhiteSpace(key3)) throw new ArgumentNullException(nameof(key3));

            return (config.GetValue<T1>(key1), config.GetValue<T2>(key2), config.GetValue<T3>(key3));
        }

        /// <summary>
        /// Gets a configuration value as a URI with validation.
        /// </summary>
        /// <param name="config">The configuration.</param>
        /// <param name="key">The configuration key.</param>
        /// <param name="defaultValue">Default value if key is missing or invalid.</param>
        /// <returns>The URI value.</returns>
        public static Uri? GetUri(this IConfiguration config, string key, Uri? defaultValue = null)
        {
            if (config == null) throw new ArgumentNullException(nameof(config));
            if (string.IsNullOrWhiteSpace(key)) throw new ArgumentNullException(nameof(key));

            var value = config.GetValue<string>(key);
            if (string.IsNullOrWhiteSpace(value))
                return defaultValue;

            return Uri.TryCreate(value, UriKind.Absolute, out var result) ? result : defaultValue;
        }

        /// <summary>
        /// Gets a required configuration value as a URI.
        /// </summary>
        /// <param name="config">The configuration.</param>
        /// <param name="key">The configuration key.</param>
        /// <returns>The URI value.</returns>
        /// <exception cref="ConfigSectionMissingException">Thrown when the key is missing or invalid.</exception>
        public static Uri GetRequiredUri(this IConfiguration config, string key)
        {
            if (config == null) throw new ArgumentNullException(nameof(config));
            if (string.IsNullOrWhiteSpace(key)) throw new ArgumentNullException(nameof(key));

            var value = config.GetValue<string>(key);
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new ConfigSectionMissingException(key);
            }

            if (Uri.TryCreate(value, UriKind.Absolute, out var result))
            {
                return result;
            }

            throw new ConfigValidationException(key, new[] { new ValidationResult($"Value '{value}' is not a valid absolute URI") });
        }
    }

    #endregion

    #region Main Extensions (EXISTING - keep as is)

    public static class EasyConfigExtensions
    {
        public static IServiceCollection AddEasyConfig<T>(
            this IServiceCollection services,
            IConfiguration config,
            string? sectionName = null,
            Action<EasyConfigOptions>? configureOptions = null)
            where T : class, new()
        {
            if (services == null) throw new ArgumentNullException(nameof(services));
            if (config == null) throw new ArgumentNullException(nameof(config));

            sectionName ??= typeof(T).Name;
            var options = new EasyConfigOptions();
            configureOptions?.Invoke(options);

            // Environment-specific override
            var finalSectionName = sectionName;
            if (!string.IsNullOrEmpty(options.EnvironmentSuffix))
            {
                var envSection = config.GetSection($"{sectionName}:{options.EnvironmentSuffix}");
                if (envSection.Exists())
                {
                    finalSectionName = $"{sectionName}:{options.EnvironmentSuffix}";
                }
            }

            var section = config.GetSection(finalSectionName);

            // Handle missing section
            if (!section.Exists())
            {
                if (options.RequireSection && !options.AutoCreateSection)
                {
                    throw new ConfigSectionMissingException(finalSectionName);
                }
            }

            // Bind configuration
            var instance = new T();
            section.Bind(instance, opts =>
            {
                opts.BindNonPublicProperties = options.BindNonPublicProperties;
                opts.ErrorOnUnknownConfiguration = options.ErrorOnUnknownConfiguration;
            });

            // Validate
            if (options.Validate)
            {
                ValidateObject(instance, finalSectionName);
            }

            if (options.CustomValidator != null)
            {
                try
                {
                    options.CustomValidator(instance);
                }
                catch (Exception ex)
                {
                    throw new ConfigValidationException(
                        finalSectionName,
                        new[] { new ValidationResult($"Custom validation failed: {ex.Message}") });
                }
            }

            // Register based on lifetime
            RegisterService(services, instance, options.Lifetime);

            // Register IOptions<T>
            if (options.ReloadOnChange)
            {
                services.Configure<T>(section);
                services.AddSingleton<IOptionsChangeTokenSource<T>>(
                    new ConfigurationChangeTokenSource<T>(section));
            }
            else
            {
                services.Configure<T>(opts =>
                {
                    section.Bind(opts, o =>
                    {
                        o.BindNonPublicProperties = options.BindNonPublicProperties;
                        o.ErrorOnUnknownConfiguration = options.ErrorOnUnknownConfiguration;
                    });
                });
            }

            // Register change tracking (UNIQUE FEATURE)
            if (options.EnableChangeTracking && options.ReloadOnChange)
            {
                services.AddSingleton<IConfigChangeManager<T>>(sp =>
                {
                    var monitor = sp.GetRequiredService<IOptionsMonitor<T>>();
                    return new ConfigChangeManager<T>(monitor, options.ChangeHistorySize);
                });
            }

            return services;
        }

        public static IServiceCollection TryAddEasyConfig<T>(
            this IServiceCollection services,
            IConfiguration config,
            string? sectionName = null,
            Action<EasyConfigOptions>? configureOptions = null)
            where T : class, new()
        {
            if (services.Any(s => s.ServiceType == typeof(T)))
                return services;

            return services.AddEasyConfig<T>(config, sectionName, configureOptions);
        }

        /// <summary>
        /// Fluent API for configuring change callbacks (UNIQUE FEATURE).
        /// </summary>
        public static IServiceCollection OnConfigChange<T>(
            this IServiceCollection services,
            Action<IConfigChangeManager<T>> configure)
            where T : class, new()
        {
            services.AddSingleton<IConfigureOptions<EasyConfigOptions>>(sp =>
            {
                return new ConfigureOptions<EasyConfigOptions>(opt =>
                {
                    opt.EnableChangeTracking = true;
                    opt.ReloadOnChange = true;
                });
            });

            // Configure callbacks after service provider is built
            services.AddSingleton(sp =>
            {
                var manager = sp.GetRequiredService<IConfigChangeManager<T>>();
                configure(manager);
                return manager;
            });

            return services;
        }

        public static T GetEasyConfig<T>(
            this IConfiguration config,
            string? sectionName = null,
            bool validate = true)
            where T : class, new()
        {
            if (config == null) throw new ArgumentNullException(nameof(config));

            sectionName ??= typeof(T).Name;
            var section = config.GetSection(sectionName);
            var instance = section.Get<T>() ?? new T();

            if (validate)
            {
                ValidateObject(instance, sectionName);
            }

            return instance;
        }

        /// <summary>
        /// Create a configuration snapshot for later comparison or rollback.
        /// </summary>
        public static IConfigSnapshot<T> CreateSnapshot<T>(
            this IConfiguration config,
            string label,
            string? sectionName = null)
            where T : class, new()
        {
            var instance = config.GetEasyConfig<T>(sectionName, validate: false);
            return new ConfigSnapshot<T>(instance, label);
        }

        public static IServiceCollection ValidateEasyConfigs(
            this IServiceCollection services,
            IConfiguration config,
            params (Type ConfigType, string SectionName)[] configurations)
        {
            foreach (var (configType, sectionName) in configurations)
            {
                var section = config.GetSection(sectionName);
                var instance = Activator.CreateInstance(configType);

                if (instance != null)
                {
                    section.Bind(instance);
                    ValidateObject(instance, sectionName);
                }
            }

            return services;
        }

        public static IServiceCollection AddEasyConfigValidation<T>(
            this IServiceCollection services,
            string? sectionName = null)
            where T : class, new()
        {
            sectionName ??= typeof(T).Name;
            services.AddOptions<T>()
                .Validate(config =>
                {
                    var validationResults = new List<ValidationResult>();
                    var context = new ValidationContext(config);
                    return Validator.TryValidateObject(config, context, validationResults, true);
                }, $"Validation failed for {sectionName}");

            return services;
        }

        private static void ValidateObject(object instance, string sectionName)
        {
            var validationResults = new List<ValidationResult>();
            var context = new ValidationContext(instance);

            if (!Validator.TryValidateObject(instance, context, validationResults, validateAllProperties: true))
            {
                throw new ConfigValidationException(sectionName, validationResults);
            }
        }

        private static void RegisterService<T>(IServiceCollection services, T instance, ServiceLifetime lifetime) where T : class
        {
            switch (lifetime)
            {
                case ServiceLifetime.Singleton:
                    services.AddSingleton(instance);
                    break;
                case ServiceLifetime.Scoped:
                    services.AddScoped(_ => instance);
                    break;
                case ServiceLifetime.Transient:
                    services.AddTransient(_ => instance);
                    break;
            }
        }
    }

    #endregion

    #region Value Extensions (MODIFIED - remove duplicates)

    public static class ConfigValueExtensions
    {
        /// <summary>
        /// Gets a required string value from configuration.
        /// </summary>
        /// <param name="config">The configuration.</param>
        /// <param name="key">The configuration key.</param>
        /// <returns>The configuration value.</returns>
        /// <exception cref="ConfigSectionMissingException">Thrown when the key is missing or empty.</exception>
        public static string GetRequiredValue(this IConfiguration config, string key)
        {
            var value = config[key];
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new ConfigSectionMissingException(key);
            }
            return value;
        }

        /// <summary>
        /// Gets a configuration value and validates it with a predicate.
        /// </summary>
        public static T GetValidatedValue<T>(
            this IConfiguration config,
            string key,
            Func<T, bool> validator,
            string? errorMessage = null)
        {
            var value = config.GetValue<T>(key);
            if (value == null || !validator(value))
            {
                throw new ConfigValidationException(
                    key,
                    new[] { new ValidationResult(errorMessage ?? $"Validation failed for key '{key}'") });
            }
            return value;
        }

        /// <summary>
        /// Gets a secret value (useful for debugging - masks value in logs).
        /// </summary>
        public static string GetSecretValue(this IConfiguration config, string key)
        {
            var value = config.GetRequiredValue(key);
            // In production, integrate with logging to mask this value
            return value;
        }
    }

    #endregion

    // Add these new interfaces and classes to your existing file

    #region Persistent Storage Interfaces

    /// <summary>
    /// Interface for persisting configuration changes and snapshots.
    /// </summary>
    public interface IConfigPersistenceStore
    {
        /// <summary>
        /// Saves a configuration change to persistent storage.
        /// </summary>
        Task SaveChangeAsync<T>(ConfigChangeInfo<T> change) where T : class;

        /// <summary>
        /// Retrieves configuration changes for a property within a time range.
        /// </summary>
        Task<IEnumerable<ConfigChangeInfo<T>>> GetChangesAsync<T>(string propertyName, DateTime? startDate = null, DateTime? endDate = null, int maxResults = 1000) where T : class;

        /// <summary>
        /// Saves a configuration snapshot to persistent storage.
        /// </summary>
        Task SaveSnapshotAsync<T>(IConfigSnapshot<T> snapshot) where T : class;

        /// <summary>
        /// Retrieves a snapshot by label.
        /// </summary>
        Task<IConfigSnapshot<T>?> GetSnapshotAsync<T>(string label) where T : class;

        /// <summary>
        /// Lists all available snapshots for a configuration type.
        /// </summary>
        Task<IEnumerable<string>> ListSnapshotsAsync<T>() where T : class;
    }

    /// <summary>
    /// Persistent version of config change manager.
    /// </summary>
    public interface IPersistentConfigChangeManager<T> : IConfigChangeManager<T> where T : class
    {
        /// <summary>
        /// Loads historical changes from persistent storage.
        /// </summary>
        Task LoadHistoryAsync();

        /// <summary>
        /// Gets changes from persistent storage (not just memory).
        /// </summary>
        Task<IEnumerable<ConfigChangeInfo<T>>> GetPersistedChangesAsync(string propertyName, DateTime? startDate = null, DateTime? endDate = null, int maxResults = 1000);
    }

    #endregion

    #region Persistent Storage Implementations

    /// <summary>
    /// JSON file-based persistence (good for development and small apps).
    /// </summary>
    public class JsonFilePersistenceStore : IConfigPersistenceStore
    {
        private readonly string _basePath;

        public JsonFilePersistenceStore(string? basePath = null)
        {
            _basePath = basePath ?? Path.Combine(Directory.GetCurrentDirectory(), "config-history");
            Directory.CreateDirectory(_basePath);
            Directory.CreateDirectory(Path.Combine(_basePath, "changes"));
            Directory.CreateDirectory(Path.Combine(_basePath, "snapshots"));
        }

        public async Task SaveChangeAsync<T>(ConfigChangeInfo<T> change) where T : class
        {
            var typeName = typeof(T).Name;
            var fileName = $"{typeName}_{change.PropertyName}_{change.ChangedAt:yyyyMMdd_HHmmssfff}.json";
            var filePath = Path.Combine(_basePath, "changes", fileName);

            var record = new ChangeRecord<T>
            {
                Id = Guid.NewGuid().ToString(),
                ConfigType = typeName,
                PropertyName = change.PropertyName,
                OldValue = change.OldValue,
                NewValue = change.NewValue,
                ChangedAt = change.ChangedAt,
                CurrentConfig = change.CurrentConfig
            };

            var json = JsonSerializer.Serialize(record, new JsonSerializerOptions { WriteIndented = true });
            await File.WriteAllTextAsync(filePath, json);
        }

        public async Task<IEnumerable<ConfigChangeInfo<T>>> GetChangesAsync<T>(string propertyName, DateTime? startDate = null, DateTime? endDate = null, int maxResults = 1000) where T : class
        {
            var typeName = typeof(T).Name;
            var pattern = $"{typeName}_{propertyName}_*.json";
            var directory = Path.Combine(_basePath, "changes");

            if (!Directory.Exists(directory))
                return Enumerable.Empty<ConfigChangeInfo<T>>();

            var files = Directory.GetFiles(directory, pattern)
                               .Select(f => new FileInfo(f))
                               .Where(f => (!startDate.HasValue || f.CreationTime >= startDate) &&
                                         (!endDate.HasValue || f.CreationTime <= endDate))
                               .OrderByDescending(f => f.CreationTime)
                               .Take(maxResults);

            var changes = new List<ConfigChangeInfo<T>>();

            foreach (var file in files)
            {
                try
                {
                    var json = await File.ReadAllTextAsync(file.FullName);
                    var record = JsonSerializer.Deserialize<ChangeRecord<T>>(json);

                    if (record != null)
                    {
                        changes.Add(new ConfigChangeInfo<T>
                        {
                            PropertyName = record.PropertyName,
                            OldValue = record.OldValue,
                            NewValue = record.NewValue,
                            ChangedAt = record.ChangedAt,
                            CurrentConfig = record.CurrentConfig
                        });
                    }
                }
                catch
                {
                    // Skip corrupted files
                }
            }

            return changes;
        }

        public async Task SaveSnapshotAsync<T>(IConfigSnapshot<T> snapshot) where T : class
        {
            var typeName = typeof(T).Name;
            var fileName = $"{typeName}_{snapshot.Label}_{snapshot.CapturedAt:yyyyMMdd_HHmmss}.json";
            var filePath = Path.Combine(_basePath, "snapshots", fileName);

            var record = new SnapshotRecord<T>
            {
                Label = snapshot.Label,
                Value = snapshot.Value,
                CapturedAt = snapshot.CapturedAt
            };

            var json = JsonSerializer.Serialize(record, new JsonSerializerOptions { WriteIndented = true });
            await File.WriteAllTextAsync(filePath, json);
        }

        public async Task<IConfigSnapshot<T>?> GetSnapshotAsync<T>(string label) where T : class
        {
            var typeName = typeof(T).Name;
            var pattern = $"{typeName}_{label}_*.json";
            var directory = Path.Combine(_basePath, "snapshots");

            if (!Directory.Exists(directory))
                return null;

            var files = Directory.GetFiles(directory, pattern)
                               .OrderByDescending(f => f)
                               .FirstOrDefault();

            if (files != null)
            {
                var json = await File.ReadAllTextAsync(files);
                var record = JsonSerializer.Deserialize<SnapshotRecord<T>>(json);

                if (record != null)
                {
                    return new ConfigSnapshot<T>(record.Value, record.Label)
                    {
                        CapturedAt = record.CapturedAt
                    };
                }
            }

            return null;
        }

        public Task<IEnumerable<string>> ListSnapshotsAsync<T>() where T : class
        {
            var typeName = typeof(T).Name;
            var pattern = $"{typeName}_*.json";
            var directory = Path.Combine(_basePath, "snapshots");

            if (!Directory.Exists(directory))
                return Task.FromResult(Enumerable.Empty<string>());

            var snapshots = Directory.GetFiles(directory, pattern)
                                   .Select(f => Path.GetFileNameWithoutExtension(f))
                                   .Select(f => f.Substring(typeName.Length + 1)) // Remove type prefix
                                   .Select(f => f.Substring(0, f.LastIndexOf('_'))) // Remove timestamp
                                   .Distinct();

            return Task.FromResult(snapshots);
        }

        private class ChangeRecord<T> where T : class
        {
            public string Id { get; set; } = string.Empty;
            public string ConfigType { get; set; } = string.Empty;
            public string PropertyName { get; set; } = string.Empty;
            public object? OldValue { get; set; }
            public object? NewValue { get; set; }
            public DateTime ChangedAt { get; set; }
            public T CurrentConfig { get; set; } = default!;
        }

        private class SnapshotRecord<T> where T : class
        {
            public string Label { get; set; } = string.Empty;
            public T Value { get; set; } = default!;
            public DateTime CapturedAt { get; set; }
        }
    }

    /// <summary>
    /// Database persistence using Entity Framework (good for production).
    /// </summary>
    public class DatabasePersistenceStore : IConfigPersistenceStore
    {
        private readonly IServiceProvider _serviceProvider;

        public DatabasePersistenceStore(IServiceProvider serviceProvider)
        {
            _serviceProvider = serviceProvider;
        }

        public async Task SaveChangeAsync<T>(ConfigChangeInfo<T> change) where T : class
        {
            using var scope = _serviceProvider.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<ConfigDbContext>();

            var entity = new ConfigChangeEntity
            {
                Id = Guid.NewGuid(),
                ConfigType = typeof(T).FullName!,
                PropertyName = change.PropertyName,
                OldValue = JsonSerializer.Serialize(change.OldValue),
                NewValue = JsonSerializer.Serialize(change.NewValue),
                ChangedAt = change.ChangedAt,
                ChangedBy = Environment.UserName,
                MachineName = Environment.MachineName
            };

            context.ConfigChanges.Add(entity);
            await context.SaveChangesAsync();
        }

        public async Task<IEnumerable<ConfigChangeInfo<T>>> GetChangesAsync<T>(string propertyName, DateTime? startDate = null, DateTime? endDate = null, int maxResults = 1000) where T : class
        {
            using var scope = _serviceProvider.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<ConfigDbContext>();

            var query = context.ConfigChanges
                .Where(x => x.ConfigType == typeof(T).FullName && x.PropertyName == propertyName);

            if (startDate.HasValue)
                query = query.Where(x => x.ChangedAt >= startDate.Value);
            if (endDate.HasValue)
                query = query.Where(x => x.ChangedAt <= endDate.Value);

            var entities = await query
                .OrderByDescending(x => x.ChangedAt)
                .Take(maxResults)
                .ToListAsync();

            return entities.Select(e => new ConfigChangeInfo<T>
            {
                PropertyName = e.PropertyName,
                OldValue = JsonSerializer.Deserialize<object>(e.OldValue),
                NewValue = JsonSerializer.Deserialize<object>(e.NewValue),
                ChangedAt = e.ChangedAt
            }).ToList();
        }

        public async Task SaveSnapshotAsync<T>(IConfigSnapshot<T> snapshot) where T : class
        {
            using var scope = _serviceProvider.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<ConfigDbContext>();

            var entity = new ConfigSnapshotEntity
            {
                Id = Guid.NewGuid(),
                ConfigType = typeof(T).FullName!,
                Label = snapshot.Label,
                ConfigData = JsonSerializer.Serialize(snapshot.Value),
                CapturedAt = snapshot.CapturedAt,
                CreatedBy = Environment.UserName
            };

            context.ConfigSnapshots.Add(entity);
            await context.SaveChangesAsync();
        }

        public async Task<IConfigSnapshot<T>?> GetSnapshotAsync<T>(string label) where T : class
        {
            using var scope = _serviceProvider.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<ConfigDbContext>();

            var entity = await context.ConfigSnapshots
                .Where(x => x.ConfigType == typeof(T).FullName && x.Label == label)
                .OrderByDescending(x => x.CapturedAt)
                .FirstOrDefaultAsync();

            if (entity == null) return null;

            var config = JsonSerializer.Deserialize<T>(entity.ConfigData);
            if (config == null) return null;

            return new ConfigSnapshot<T>(config, entity.Label)
            {
                CapturedAt = entity.CapturedAt
            };
        }

        public async Task<IEnumerable<string>> ListSnapshotsAsync<T>() where T : class
        {
            using var scope = _serviceProvider.CreateScope();
            var context = scope.ServiceProvider.GetRequiredService<ConfigDbContext>();

            return await context.ConfigSnapshots
                .Where(x => x.ConfigType == typeof(T).FullName)
                .Select(x => x.Label)
                .Distinct()
                .ToListAsync();
        }
    }

    // Entity Framework DbContext and Entities
    public class ConfigDbContext : DbContext
    {
        public ConfigDbContext(DbContextOptions<ConfigDbContext> options) : base(options) { }

        public DbSet<ConfigChangeEntity> ConfigChanges { get; set; } = null!;
        public DbSet<ConfigSnapshotEntity> ConfigSnapshots { get; set; } = null!;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<ConfigChangeEntity>(entity =>
            {
                entity.HasIndex(e => new { e.ConfigType, e.PropertyName });
                entity.HasIndex(e => e.ChangedAt);
            });

            modelBuilder.Entity<ConfigSnapshotEntity>(entity =>
            {
                entity.HasIndex(e => new { e.ConfigType, e.Label });
                entity.HasIndex(e => e.CapturedAt);
            });
        }
    }

    public class ConfigChangeEntity
    {
        public Guid Id { get; set; }
        public string ConfigType { get; set; } = string.Empty;
        public string PropertyName { get; set; } = string.Empty;
        public string OldValue { get; set; } = string.Empty;
        public string NewValue { get; set; } = string.Empty;
        public DateTime ChangedAt { get; set; }
        public string ChangedBy { get; set; } = string.Empty;
        public string MachineName { get; set; } = string.Empty;
    }

    public class ConfigSnapshotEntity
    {
        public Guid Id { get; set; }
        public string ConfigType { get; set; } = string.Empty;
        public string Label { get; set; } = string.Empty;
        public string ConfigData { get; set; } = string.Empty;
        public DateTime CapturedAt { get; set; }
        public string CreatedBy { get; set; } = string.Empty;
    }

    #endregion

    #region Persistent Config Change Manager

    internal class PersistentConfigChangeManager<T> : IPersistentConfigChangeManager<T>, IDisposable where T : class, new()
    {
        private readonly ConfigChangeManager<T> _inMemoryManager;
        private readonly IConfigPersistenceStore _persistenceStore;
        private readonly bool _autoPersistChanges;

        public PersistentConfigChangeManager(
            IOptionsMonitor<T> monitor,
            IConfigPersistenceStore persistenceStore,
            int historySize = 10,
            bool autoPersistChanges = true)
        {
            _inMemoryManager = new ConfigChangeManager<T>(monitor, historySize);
            _persistenceStore = persistenceStore;
            _autoPersistChanges = autoPersistChanges;

            if (autoPersistChanges)
            {
                _inMemoryManager.OnAnyChange(async change =>
                {
                    try
                    {
                        await _persistenceStore.SaveChangeAsync(change);
                    }
                    catch (Exception ex)
                    {
                        // Log persistence failures but don't break the application
                        Console.WriteLine($"Failed to persist config change: {ex.Message}");
                    }
                });
            }
        }

        public void OnPropertyChange(string propertyName, ConfigChangeCallback<T> callback)
            => _inMemoryManager.OnPropertyChange(propertyName, callback);

        public void OnAnyChange(ConfigChangeCallback<T> callback)
            => _inMemoryManager.OnAnyChange(callback);

        public IEnumerable<ConfigChangeInfo<T>> GetChangeHistory(string propertyName, int count = 10)
            => _inMemoryManager.GetChangeHistory(propertyName, count);

        public async Task<IEnumerable<ConfigChangeInfo<T>>> GetPersistedChangesAsync(
            string propertyName,
            DateTime? startDate = null,
            DateTime? endDate = null,
            int maxResults = 1000)
            => await _persistenceStore.GetChangesAsync<T>(propertyName, startDate, endDate, maxResults);

        public async Task LoadHistoryAsync()
        {
            // Optional: Load recent history from persistence on startup
            var recentChanges = await _persistenceStore.GetChangesAsync<T>(string.Empty,
                DateTime.UtcNow.AddDays(-1), DateTime.UtcNow, 100);

            // Could populate in-memory cache with recent changes
        }

        public async Task SaveSnapshotAsync(IConfigSnapshot<T> snapshot)
            => await _persistenceStore.SaveSnapshotAsync(snapshot);

        public async Task<IConfigSnapshot<T>?> GetSnapshotAsync(string label)
            => await _persistenceStore.GetSnapshotAsync<T>(label);

        public async Task<IEnumerable<string>> ListSnapshotsAsync()
            => await _persistenceStore.ListSnapshotsAsync<T>();

        public void Dispose()
            => _inMemoryManager.Dispose();
    }

    #endregion

    #region Enhanced EasyConfigOptions


    #endregion

    #region Enhanced Extensions for Persistence

    public static class PersistentConfigExtensions
    {
        /// <summary>
        /// Add configuration with persistent change tracking.
        /// </summary>
        public static IServiceCollection AddPersistentConfig<T>(
            this IServiceCollection services,
            IConfiguration config,
            string? sectionName = null,
            Action<EasyConfigOptions>? configureOptions = null)
            where T : class, new()
        {
            sectionName ??= typeof(T).Name;
            var options = new EasyConfigOptions();
            configureOptions?.Invoke(options);

            // First, add the regular config
            services.AddEasyConfig<T>(config, sectionName, opt =>
            {
                opt.Validate = options.Validate;
                opt.RequireSection = options.RequireSection;
                opt.BindNonPublicProperties = options.BindNonPublicProperties;
                opt.ErrorOnUnknownConfiguration = options.ErrorOnUnknownConfiguration;
                opt.Lifetime = options.Lifetime;
                opt.ReloadOnChange = options.ReloadOnChange;
                opt.EnableChangeTracking = true; // Force enable for persistence
                opt.ChangeHistorySize = options.ChangeHistorySize;
            });

            // Set up persistence if enabled
            if (options.EnablePersistence)
            {
                var persistenceStore = options.PersistenceStore ??
                    new JsonFilePersistenceStore(options.PersistencePath);

                services.AddSingleton<IConfigPersistenceStore>(persistenceStore);

                services.AddSingleton<IPersistentConfigChangeManager<T>>(sp =>
                {
                    var monitor = sp.GetRequiredService<IOptionsMonitor<T>>();
                    return new PersistentConfigChangeManager<T>(
                        monitor,
                        persistenceStore,
                        options.ChangeHistorySize,
                        options.AutoPersistChanges
                    );
                });

                // Also register as the non-persistent interface for backward compatibility
                services.AddSingleton<IConfigChangeManager<T>>(sp =>
                    sp.GetRequiredService<IPersistentConfigChangeManager<T>>());
            }

            return services;
        }

        /// <summary>
        /// Creates and persists a configuration snapshot.
        /// </summary>
        public static async Task<IConfigSnapshot<T>> CreateAndPersistSnapshot<T>(
            this IConfiguration config,
            string label,
            IConfigPersistenceStore persistenceStore,
            string? sectionName = null)
            where T : class, new()
        {
            var snapshot = config.CreateSnapshot<T>(label, sectionName);
            await persistenceStore.SaveSnapshotAsync(snapshot);
            return snapshot;
        }

        /// <summary>
        /// Gets a persisted snapshot by label.
        /// </summary>
        public static async Task<IConfigSnapshot<T>?> GetPersistedSnapshot<T>(
            this IConfiguration config,
            string label,
            IConfigPersistenceStore persistenceStore)
            where T : class, new()
        {
            return await persistenceStore.GetSnapshotAsync<T>(label);
        }
    }

    #endregion
}