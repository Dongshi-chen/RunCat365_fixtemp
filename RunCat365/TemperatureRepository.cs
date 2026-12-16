// Copyright 2025 Takuto Nakamura
//
//    Licensed under the Apache License, Version 2.0 (the "License");
//    you may not use this file except in compliance with the License.
//    You may obtain a copy of the License at
//
//        http://www.apache.org/licenses/LICENSE-2.0
//
//    Unless required by applicable law or agreed to in writing, software
//    distributed under the License is distributed on an "AS IS" BASIS,
//    WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
//    See the License for the specific language governing permissions and
//    limitations under the License.

using LibreHardwareMonitor.Hardware;
using RunCat365.Properties;
using System.Diagnostics;
using System.Globalization;

namespace RunCat365
{
    struct TemperatureInfo
    {
        internal float? CpuCelsius { get; set; }
        internal float? GpuCelsius { get; set; }
        internal float? FallbackAverageCelsius { get; set; }
        internal float? FallbackMaximumCelsius { get; set; }
    }

    internal static class TemperatureInfoExtension
    {
        private const float CELSIUS_TO_FAHRENHEIT_SCALE = 9.0f / 5.0f;
        private const float CELSIUS_TO_FAHRENHEIT_OFFSET = 32.0f;

        internal static string GetDescription(this TemperatureInfo temperatureInfo, TemperatureUnit unit)
        {
            var resolvedUnit = unit.Resolve();
            if (temperatureInfo.CpuCelsius.HasValue && temperatureInfo.GpuCelsius.HasValue)
            {
                var cpu = temperatureInfo.CpuCelsius.Value.ToLocalizedTemperatureText(resolvedUnit);
                var gpu = temperatureInfo.GpuCelsius.Value.ToLocalizedTemperatureText(resolvedUnit);
                return $"{Strings.SystemInfo_Temperature}: {Strings.SystemInfo_CPU} {cpu} / {Strings.SystemInfo_GPU} {gpu}";
            }
            if (temperatureInfo.CpuCelsius.HasValue)
            {
                var cpu = temperatureInfo.CpuCelsius.Value.ToLocalizedTemperatureText(resolvedUnit);
                return $"{Strings.SystemInfo_Temperature}: {Strings.SystemInfo_CPU} {cpu}";
            }
            if (temperatureInfo.GpuCelsius.HasValue)
            {
                var gpu = temperatureInfo.GpuCelsius.Value.ToLocalizedTemperatureText(resolvedUnit);
                return $"{Strings.SystemInfo_Temperature}: {Strings.SystemInfo_GPU} {gpu}";
            }
            if (temperatureInfo.FallbackMaximumCelsius.HasValue)
            {
                var fallbackMax = temperatureInfo.FallbackMaximumCelsius.Value.ToLocalizedTemperatureText(resolvedUnit);
                return $"{Strings.SystemInfo_Temperature}: {fallbackMax}";
            }
            return string.Empty;
        }

        internal static List<string> GenerateIndicator(this TemperatureInfo temperatureInfo, TemperatureUnit unit)
        {
            var resolvedUnit = unit.Resolve();
            var lines = new List<string>
            {
                TreeFormatter.CreateRoot($"{Strings.SystemInfo_Temperature}:")
            };

            if (temperatureInfo.CpuCelsius.HasValue || temperatureInfo.GpuCelsius.HasValue)
            {
                var items = new List<string>(2);
                if (temperatureInfo.CpuCelsius.HasValue)
                {
                    var cpuText = temperatureInfo.CpuCelsius.Value.ToLocalizedTemperatureText(resolvedUnit);
                    items.Add($"{Strings.SystemInfo_CPU}: {cpuText}");
                }
                if (temperatureInfo.GpuCelsius.HasValue)
                {
                    var gpuText = temperatureInfo.GpuCelsius.Value.ToLocalizedTemperatureText(resolvedUnit);
                    items.Add($"{Strings.SystemInfo_GPU}: {gpuText}");
                }

                for (int i = 0; i < items.Count; i++)
                {
                    lines.Add(TreeFormatter.CreateNode(items[i], i == items.Count - 1));
                }
            }
            else if (temperatureInfo.FallbackAverageCelsius.HasValue && temperatureInfo.FallbackMaximumCelsius.HasValue)
            {
                var avgText = temperatureInfo.FallbackAverageCelsius.Value.ToLocalizedTemperatureText(resolvedUnit);
                var maxText = temperatureInfo.FallbackMaximumCelsius.Value.ToLocalizedTemperatureText(resolvedUnit);
                lines.Add(TreeFormatter.CreateNode($"{Strings.SystemInfo_Average}: {avgText}", false));
                lines.Add(TreeFormatter.CreateNode($"{Strings.SystemInfo_Maximum}: {maxText}", true));
            }

            return lines;
        }

        private static string ToLocalizedTemperatureText(this float temperatureCelsius, TemperatureUnit resolvedUnit)
        {
            var useFahrenheit = resolvedUnit == TemperatureUnit.Fahrenheit;
            var value = useFahrenheit
                ? temperatureCelsius * CELSIUS_TO_FAHRENHEIT_SCALE + CELSIUS_TO_FAHRENHEIT_OFFSET
                : temperatureCelsius;
            var format = useFahrenheit
                ? Strings.SystemInfo_TemperatureFahrenheitFormat
                : Strings.SystemInfo_TemperatureCelsiusFormat;
            return string.Format(CultureInfo.CurrentCulture, format, value);
        }
    }

    internal sealed class TemperaturePerformanceCounters : InstancedPerformanceCounters
    {
        protected override string CategoryName => "Thermal Zone Information";
        protected override string CounterName => "Temperature";

        internal static TemperaturePerformanceCounters? TryCreate()
        {
            var instance = new TemperaturePerformanceCounters();
            return instance.TryInitialize() ? instance : null;
        }
    }

    internal class TemperatureRepository
    {
        private const float KELVIN_TO_CELSIUS_OFFSET = 273.15f;
        private const float MIN_VALID_TEMPERATURE_CELSIUS = -50.0f;
        private const float MAX_VALID_TEMPERATURE_CELSIUS = 150.0f;
        private const int REFRESH_INTERVAL_TICKS = 30;

        private static readonly string[] PreferredCpuSensorNames =
        [
            "CPU Package",
            "Core (Tctl/Tdie)",
            "Tctl/Tdie",
            "Package",
            "Core Average",
            "Core Max"
        ];

        private Computer? computer;
        private readonly TemperaturePerformanceCounters? counters;
        private TemperatureInfo? temperatureInfo;
        private int ticksSinceLastRefresh;

        internal bool IsAvailable => computer is not null || counters is not null;

        internal TemperatureRepository()
        {
            computer = TryOpenComputer();
            counters = TemperaturePerformanceCounters.TryCreate();
        }

        private static Computer? TryOpenComputer()
        {
            var instance = new Computer
            {
                IsCpuEnabled = true,
                IsGpuEnabled = true
            };
            try
            {
                instance.Open();
                return instance;
            }
            catch (Exception exception)
            {
                Debug.WriteLine($"TemperatureRepository: Computer.Open failed: {exception.Message}");
                try
                {
                    instance.Close();
                }
                catch
                {
                    // Ignore cleanup error after failed open.
                }
                return null;
            }
        }

        internal void Update()
        {
            if (TryReadHardwareTemperatures(out var cpuCelsius, out var gpuCelsius))
            {
                temperatureInfo = new TemperatureInfo
                {
                    CpuCelsius = cpuCelsius,
                    GpuCelsius = gpuCelsius
                };
                return;
            }

            if (counters is null)
            {
                temperatureInfo = null;
                return;
            }

            ticksSinceLastRefresh += 1;
            if (REFRESH_INTERVAL_TICKS <= ticksSinceLastRefresh)
            {
                ticksSinceLastRefresh = 0;
                counters.RefreshInstances();
            }

            var rawValues = counters.ReadValues();
            var temperaturesCelsius = new List<float>(rawValues.Count);
            foreach (var temperatureKelvin in rawValues)
            {
                if (temperatureKelvin <= 0) continue;
                var temperatureCelsius = temperatureKelvin - KELVIN_TO_CELSIUS_OFFSET;
                if (!IsValidTemperature(temperatureCelsius)) continue;
                temperaturesCelsius.Add(temperatureCelsius);
            }

            temperatureInfo = temperaturesCelsius.Count == 0
                ? null
                : new TemperatureInfo
                {
                    FallbackAverageCelsius = temperaturesCelsius.Average(),
                    FallbackMaximumCelsius = temperaturesCelsius.Max()
                };
        }

        private bool TryReadHardwareTemperatures(out float? cpuCelsius, out float? gpuCelsius)
        {
            cpuCelsius = null;
            gpuCelsius = null;
            if (computer is null) return false;

            float? maxCpuTemp = null;
            float? maxGpuTemp = null;

            foreach (var hardware in computer.Hardware)
            {
                try
                {
                    hardware.Update();
                    foreach (var subHardware in hardware.SubHardware)
                    {
                        subHardware.Update();
                    }
                }
                catch (Exception exception)
                {
                    Debug.WriteLine($"TemperatureRepository: hardware update failed for {hardware.Name}: {exception.Message}");
                    continue;
                }

                if (hardware.HardwareType == HardwareType.Cpu)
                {
                    var selectedCpu = SelectCpuTemperature(hardware);
                    if (selectedCpu.HasValue)
                    {
                        maxCpuTemp = maxCpuTemp.HasValue
                            ? Math.Max(maxCpuTemp.Value, selectedCpu.Value)
                            : selectedCpu.Value;
                    }
                }
                else if (hardware.HardwareType is HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel)
                {
                    var selectedGpu = SelectGpuTemperature(hardware);
                    if (selectedGpu.HasValue)
                    {
                        maxGpuTemp = maxGpuTemp.HasValue
                            ? Math.Max(maxGpuTemp.Value, selectedGpu.Value)
                            : selectedGpu.Value;
                    }
                }
            }

            cpuCelsius = maxCpuTemp;
            gpuCelsius = maxGpuTemp;
            return cpuCelsius.HasValue || gpuCelsius.HasValue;
        }

        private static float? SelectCpuTemperature(IHardware hardware)
        {
            var validSensors = CollectValidTemperatureSensors(hardware)
                .Where(sensor => !sensor.Name.Contains("Distance to TjMax", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (validSensors.Count == 0) return null;

            foreach (var preferredName in PreferredCpuSensorNames)
            {
                var match = validSensors.FirstOrDefault(
                    sensor => string.Equals(sensor.Name, preferredName, StringComparison.OrdinalIgnoreCase)
                ) ?? validSensors.FirstOrDefault(
                    sensor => sensor.Name.Contains(preferredName, StringComparison.OrdinalIgnoreCase)
                );

                if (match is not null && match.Value.HasValue)
                {
                    return match.Value.Value;
                }
            }

            return validSensors.Max(sensor => sensor.Value!.Value);
        }

        private static float? SelectGpuTemperature(IHardware hardware)
        {
            var validSensors = CollectValidTemperatureSensors(hardware).ToList();
            if (validSensors.Count == 0) return null;

            var gpuCore = validSensors.FirstOrDefault(
                sensor => string.Equals(sensor.Name, "GPU Core", StringComparison.OrdinalIgnoreCase)
            ) ?? validSensors.FirstOrDefault(
                sensor => sensor.Name.Contains("GPU Core", StringComparison.OrdinalIgnoreCase)
            );
            if (gpuCore is not null && gpuCore.Value.HasValue)
            {
                return gpuCore.Value.Value;
            }

            var nonHotSpotOrMemory = validSensors.FirstOrDefault(
                sensor => !sensor.Name.Contains("Hot Spot", StringComparison.OrdinalIgnoreCase)
                    && !sensor.Name.Contains("Memory", StringComparison.OrdinalIgnoreCase)
            );
            if (nonHotSpotOrMemory is not null && nonHotSpotOrMemory.Value.HasValue)
            {
                return nonHotSpotOrMemory.Value.Value;
            }

            return validSensors[0].Value;
        }

        private static IEnumerable<ISensor> CollectValidTemperatureSensors(IHardware hardware)
        {
            foreach (var sensor in EnumerateTemperatureSensors(hardware))
            {
                if (sensor.Value is float value && IsValidTemperature(value))
                {
                    yield return sensor;
                }
            }
        }

        private static IEnumerable<ISensor> EnumerateTemperatureSensors(IHardware hardware)
        {
            foreach (var sensor in hardware.Sensors)
            {
                if (sensor.SensorType == SensorType.Temperature)
                {
                    yield return sensor;
                }
            }

            foreach (var subHardware in hardware.SubHardware)
            {
                foreach (var sensor in EnumerateTemperatureSensors(subHardware))
                {
                    yield return sensor;
                }
            }
        }

        private static bool IsValidTemperature(float temperatureCelsius)
        {
            return float.IsFinite(temperatureCelsius)
                && temperatureCelsius is >= MIN_VALID_TEMPERATURE_CELSIUS and <= MAX_VALID_TEMPERATURE_CELSIUS;
        }

        internal TemperatureInfo? Get()
        {
            return temperatureInfo;
        }

        internal void Close()
        {
            if (computer is not null)
            {
                try
                {
                    computer.Close();
                }
                catch (Exception exception)
                {
                    Debug.WriteLine($"TemperatureRepository: Computer.Close failed: {exception.Message}");
                }
                computer = null;
            }
            counters?.Close();
        }
    }
}
