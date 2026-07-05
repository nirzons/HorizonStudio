using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Threading;
using NINA.Profile.Interfaces;
using NINA.Equipment.Interfaces.Mediator;
using NINA.Astrometry;
using NINA.Core.Utility;
using NINA.Equipment.Model;
using NINA.Core.Model.Equipment;
using NINA.Equipment.Equipment.MyTelescope;

namespace NirZonshine.NINA.HorizonStudio.Services {
    public class SafetyManager : INotifyPropertyChanged, IDisposable, ITelescopeConsumer {
        private readonly IProfileService _profileService;
        private readonly ITelescopeMediator _telescopeMediator;
        private readonly SettingsManager _settingsManager;
        private readonly Timer _heartbeatTimer;
        private bool _disposed;

        private readonly object _telescopeInfoLock = new object();
        private TelescopeInfo _latestTelescopeInfo;

        private readonly object _slewRegistrationLock = new object();
        private bool _isPluginSlewInFlight;
        private bool _pluginSlewStarted;
        private DateTime _pluginSlewRegisteredTime = DateTime.MinValue;

        private HorizontalCoordinates _cachedSunPosition;
        private DateTime _lastSunPositionCalculationTime = DateTime.MinValue;

        private bool _isSolarSafetyAlert;
        private bool _isZenithSafetyAlert;
        private bool _isHorizonSafetyAlert;
        private string _safetyMessage = "All safety systems nominal.";

        public event PropertyChangedEventHandler PropertyChanged;

        public SafetyManager(IProfileService profileService, ITelescopeMediator telescopeMediator, SettingsManager settingsManager) {
            _profileService = profileService ?? throw new ArgumentNullException(nameof(profileService));
            _telescopeMediator = telescopeMediator ?? throw new ArgumentNullException(nameof(telescopeMediator));
            _settingsManager = settingsManager ?? throw new ArgumentNullException(nameof(settingsManager));

            // Register for telescope property updates
            _telescopeMediator.RegisterConsumer(this);

            // Start a 4Hz (250ms) safety monitoring heartbeat
            _heartbeatTimer = new Timer(SafetyHeartbeat, null, TimeSpan.Zero, TimeSpan.FromMilliseconds(250));
        }

        // FIX #1: All writes to _latestTelescopeInfo are now guarded by the lock.
        public void UpdateDeviceInfo(TelescopeInfo deviceInfo) {
            lock (_telescopeInfoLock) {
                _latestTelescopeInfo = deviceInfo;
            }
        }

        public bool IsSolarSafetyAlert {
            get => _isSolarSafetyAlert;
            private set { if (_isSolarSafetyAlert != value) { _isSolarSafetyAlert = value; OnPropertyChanged(); } }
        }

        public bool IsZenithSafetyAlert {
            get => _isZenithSafetyAlert;
            private set { if (_isZenithSafetyAlert != value) { _isZenithSafetyAlert = value; OnPropertyChanged(); } }
        }

        public bool IsHorizonSafetyAlert {
            get => _isHorizonSafetyAlert;
            private set { if (_isHorizonSafetyAlert != value) { _isHorizonSafetyAlert = value; OnPropertyChanged(); } }
        }

        public string SafetyMessage {
            get => _safetyMessage;
            private set { if (_safetyMessage != value) { _safetyMessage = value; OnPropertyChanged(); } }
        }

        public void RegisterPluginSlew() {
            lock (_slewRegistrationLock) {
                _isPluginSlewInFlight = true;
                _pluginSlewStarted = false;
                _pluginSlewRegisteredTime = DateTime.UtcNow;
            }
        }

        private void SafetyHeartbeat(object state) {
            if (_disposed) return;

            try {
                if (_telescopeMediator == null || _telescopeMediator.GetInfo()?.Connected != true) {
                    return;
                }

                // FIX #1: Read the latest telescope info under the lock to get a consistent snapshot.
                // FIX #17: Removed dead GetCurrentPosition() COM call — position comes from _latestTelescopeInfo.
                TelescopeInfo telescopeInfo;
                lock (_telescopeInfoLock) {
                    telescopeInfo = _latestTelescopeInfo;
                }

                if (telescopeInfo == null) return;

                double currentAlt = telescopeInfo.Altitude;
                double currentAz = telescopeInfo.Azimuth;

                bool isZenithAlert = false;
                bool isSolarAlert = false;
                bool isHorizonAlert = false;
                bool isUtpZone = false;

                // 1. Zenith Proximity Check
                if (_settingsManager.EnableZenithSafety && currentAlt > 85.0) {
                    isZenithAlert = true;
                }

                // 2. Solar Proximity Check
                var sunCoords = CalculateSunPosition();
                double angularDistance = 0;
                double threshold = _settingsManager.SafetyThreshold;
                if (sunCoords != null) {
                    angularDistance = CalculateAngularDistance(currentAlt, currentAz, sunCoords.Alt, sunCoords.Az);
                    if (angularDistance < threshold) {
                        isSolarAlert = true;
                    }
                }

                // 3. Horizon & UTP Lock Check
                if (_settingsManager.HorizonLockEnabled) {
                    double lat = (telescopeInfo.SiteLatitude != 0.0)
                        ? telescopeInfo.SiteLatitude
                        : (_profileService?.ActiveProfile?.AstrometrySettings?.Latitude ?? 0.0);
                    bool isNorthern = lat >= 0.0;
                    isUtpZone = isNorthern ? (currentAz >= 340.0 || currentAz <= 20.0) : (currentAz >= 160.0 && currentAz <= 200.0);
                    double minAlt = isUtpZone ? 15.0 : 0.0;

                    if (currentAlt < minAlt) {
                        isHorizonAlert = true;
                    }
                }

                IsZenithSafetyAlert = isZenithAlert;
                IsSolarSafetyAlert = isSolarAlert;
                IsHorizonSafetyAlert = isHorizonAlert;

                if (isZenithAlert) {
                    SafetyMessage = $"[SAFETY WARNING] Zenith zone: Altitude is {currentAlt:F2}° (Limit: 85.0°).";
                } else if (isSolarAlert) {
                    if (_settingsManager.EnableSolarSafety) {
                        SafetyMessage = $"[SAFETY WARNING] Solar Proximity: Mount is {angularDistance:F2}° from the Sun (Threshold: {threshold}°).";
                    } else {
                        SafetyMessage = $"⚠ SOLAR ZONE WARNING: Mount is {angularDistance:F2}° from the Sun. Safety Lockout is DISABLED.";
                    }
                } else if (isHorizonAlert) {
                    if (isUtpZone) {
                        SafetyMessage = $"[SAFETY WARNING] UTP zone: Altitude is {currentAlt:F2}° (Limit: 15.0°).";
                    } else {
                        SafetyMessage = $"[SAFETY WARNING] Horizon zone: Altitude is {currentAlt:F2}° (Limit: 0.0°).";
                    }
                } else {
                    SafetyMessage = "All safety systems nominal.";
                }

                // Active Travel Intercept for Plugin-Initiated Slews
                bool checkViolation = false;
                lock (_slewRegistrationLock) {
                    if (_isPluginSlewInFlight) {
                        if (telescopeInfo.Slewing) {
                            _pluginSlewStarted = true;
                        }

                        // Fallback timeout to prevent getting stuck in-flight forever
                        double elapsedSeconds = (DateTime.UtcNow - _pluginSlewRegisteredTime).TotalSeconds;
                        if (elapsedSeconds > 60.0) {
                            _isPluginSlewInFlight = false;
                        } else if (_pluginSlewStarted && !telescopeInfo.Slewing) {
                            // Slew has started and now stopped!
                            _isPluginSlewInFlight = false;
                        } else if (_pluginSlewStarted) {
                            // Slew is actively moving
                            checkViolation = true;
                        }
                    }
                }

                if (checkViolation) {
                    bool isViolation = false;
                    string violationType = string.Empty;

                    if (isZenithAlert && _settingsManager.EnableZenithSafety) {
                        isViolation = true;
                        violationType = "Zenith Limit (>85.0°)";
                    } else if (isSolarAlert && _settingsManager.EnableSolarSafety) {
                        isViolation = true;
                        violationType = $"Solar Zone limit ({angularDistance:F2}° from Sun)";
                    } else if (isHorizonAlert && _settingsManager.HorizonLockEnabled) {
                        isViolation = true;
                        violationType = "Horizon/UTP limit";
                    }

                    if (isViolation) {
                        lock (_slewRegistrationLock) {
                            _isPluginSlewInFlight = false;
                        }

                        try {
                            _telescopeMediator.StopSlew();
                            Logger.Error($"[Horizon Studio] Travel Safety Interceptor triggered: Slew stopped due to {violationType}.");
                            global::NINA.Core.Utility.Notification.Notification.ShowError($"[SAFETY SHUTDOWN] Slew aborted! Mount entered {violationType} during travel.");
                        } catch (Exception ex) {
                            Logger.Error($"[Horizon Studio] Travel Safety Interceptor failed to stop mount: {ex.Message}");
                        }
                    }
                }
            } catch (Exception ex) {
                Logger.Error($"[Horizon Studio] Safety heartbeat failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Validates if a target Alt/Az position is safe before initiating a slew.
        /// </summary>
        public bool IsTargetPositionSafe(double targetAlt, double targetAz, out string violationReason) {
            violationReason = string.Empty;

            // 1. Zenith Check
            if (_settingsManager.EnableZenithSafety && targetAlt > 85.0) {
                violationReason = $"Target Altitude ({targetAlt:F2}°) exceeds the safety limit of 85.0°.\nDisable 'Zenith Lock' to bypass.";
                return false;
            }

            // 2. Solar Check
            if (_settingsManager.EnableSolarSafety) {
                var sunCoords = CalculateSunPosition();
                if (sunCoords != null) {
                    double angularDistance = CalculateAngularDistance(targetAlt, targetAz, sunCoords.Alt, sunCoords.Az);
                    double threshold = _settingsManager.SafetyThreshold;
                    if (angularDistance < threshold) {
                        violationReason = $"Target slew is {angularDistance:F2}° from the Sun. Safety lockout threshold is {threshold}°.\nDisable 'Solar Safety' to bypass.";
                        return false;
                    }
                }
            }

            // 3. Horizon & UTP Lock Check
            if (_settingsManager.HorizonLockEnabled) {
                double lat = _telescopeMediator?.GetInfo()?.SiteLatitude ?? _profileService?.ActiveProfile?.AstrometrySettings?.Latitude ?? 0.0;
                bool isNorthern = lat >= 0.0;
                bool isUtpZone = isNorthern ? (targetAz >= 340.0 || targetAz <= 20.0) : (targetAz >= 160.0 && targetAz <= 200.0);
                double minAlt = isUtpZone ? 15.0 : 0.0;

                if (targetAlt < minAlt) {
                    if (isUtpZone) {
                        violationReason = $"Target Altitude ({targetAlt:F2}°) is below the polar meridian safety floor of 15.0° (UTP zone).\nDisable 'Horiz. Lock' to bypass.";
                    } else {
                        violationReason = $"Target Altitude ({targetAlt:F2}°) is below the horizontal limit of 0.0°.\nDisable 'Horiz. Lock' to bypass.";
                    }
                    return false;
                }
            }

            return true;
        }


        private class HorizontalCoordinates {
            public double Alt { get; }
            public double Az { get; }
            public HorizontalCoordinates(double alt, double az) {
                Alt = alt;
                Az = az;
            }
        }

        /// <summary>
        /// Calculates the solar coordinates (Alt, Az) based on observer location and time.
        /// Uses low-precision standard solar position formulas (accurate to ~0.01°).
        /// </summary>
        private HorizontalCoordinates CalculateSunPosition() {
            try {
                if (_profileService?.ActiveProfile?.AstrometrySettings == null) return null;

                DateTime utcNow = DateTime.UtcNow;
                if (_cachedSunPosition != null && (utcNow - _lastSunPositionCalculationTime).TotalSeconds < 1.0) {
                    return _cachedSunPosition;
                }

                double lat = _profileService.ActiveProfile.AstrometrySettings.Latitude;
                double lon = _profileService.ActiveProfile.AstrometrySettings.Longitude;

                // Days since J2000.0 epoch (noon 1 Jan 2000 UTC)
                double d = (utcNow - new DateTime(2000, 1, 1, 12, 0, 0, DateTimeKind.Utc)).TotalDays;

                // Mean anomaly of the Sun
                double g = 357.529 + 0.98560028 * d;
                double gRad = g * Math.PI / 180.0;

                // Mean longitude of the Sun
                double q = 280.459 + 0.98564736 * d;

                // Geocentric ecliptic longitude of the Sun
                double L = q + 1.915 * Math.Sin(gRad) + 0.020 * Math.Sin(2 * gRad);
                double LRad = L * Math.PI / 180.0;

                // Obliquity of the ecliptic
                double e = 23.439 - 0.00000036 * d;
                double eRad = e * Math.PI / 180.0;

                // Sun's Right Ascension and Declination
                double raRad = Math.Atan2(Math.Cos(eRad) * Math.Sin(LRad), Math.Cos(LRad));
                double decRad = Math.Asin(Math.Sin(eRad) * Math.Sin(LRad));

                // Local Sidereal Time (LST) calculation
                double julianDays = d + 2451545.0;
                double T = (julianDays - 2451545.0) / 36525.0;
                double gmst = 280.46061837 + 360.98564736629 * (julianDays - 2451545.0) + T * T * (0.000387933 - T / 38710000.0);
                double lst = (gmst + lon) % 360.0;
                double lstRad = lst * Math.PI / 180.0;

                // Hour Angle (HA)
                double haRad = lstRad - raRad;

                // Latitude in radians
                double latRad = lat * Math.PI / 180.0;

                // Altitude
                double sinAlt = Math.Sin(latRad) * Math.Sin(decRad) + Math.Cos(latRad) * Math.Cos(decRad) * Math.Cos(haRad);
                double altRad = Math.Asin(sinAlt);
                double alt = altRad * 180.0 / Math.PI;

                // Azimuth
                double cosAz = (Math.Sin(decRad) - Math.Sin(latRad) * sinAlt) / (Math.Cos(latRad) * Math.Cos(altRad));
                double sinAz = -Math.Cos(decRad) * Math.Sin(haRad) / Math.Cos(altRad);
                double azRad = Math.Atan2(sinAz, cosAz);
                double az = (azRad * 180.0 / Math.PI + 360.0) % 360.0;

                _cachedSunPosition = new HorizontalCoordinates(alt, az);
                _lastSunPositionCalculationTime = utcNow;
                return _cachedSunPosition;
            } catch {
                return null;
            }
        }

        private double CalculateAngularDistance(double alt1, double az1, double alt2, double az2) {
            double rAlt1 = alt1 * Math.PI / 180.0;
            double rAz1 = az1 * Math.PI / 180.0;
            double rAlt2 = alt2 * Math.PI / 180.0;
            double rAz2 = az2 * Math.PI / 180.0;

            double cosDist = Math.Sin(rAlt1) * Math.Sin(rAlt2) + Math.Cos(rAlt1) * Math.Cos(rAlt2) * Math.Cos(rAz1 - rAz2);
            // Clamp to avoid float precision issues beyond [-1, 1]
            cosDist = Math.Max(-1.0, Math.Min(1.0, cosDist));
            return Math.Acos(cosDist) * 180.0 / Math.PI;
        }

        public void Dispose() {
            if (_disposed) return;
            _disposed = true;

            // FIX #2: Use Timer.Dispose(WaitHandle) to block until any currently-executing
            // SafetyHeartbeat callback has fully completed before we call RemoveConsumer.
            // This prevents the heartbeat from accessing a half-torn-down object.
            using var callbackDone = new ManualResetEvent(false);
            _heartbeatTimer?.Dispose(callbackDone);
            // Wait up to 2 seconds for the in-flight callback to finish.
            callbackDone.WaitOne(TimeSpan.FromSeconds(2));

            try { _telescopeMediator.RemoveConsumer(this); } catch { }
        }

        // FIX #6: All PropertyChanged notifications are marshalled to the UI dispatcher.
        // SafetyHeartbeat runs on a System.Threading.Timer thread-pool thread, and WPF
        // property bindings require notifications to arrive on the UI thread.
        protected virtual void OnPropertyChanged([CallerMemberName] string propertyName = null) {
            var handler = PropertyChanged;
            if (handler == null) return;
            var app = System.Windows.Application.Current;
            if (app == null) {
                // Application is shutting down — fire inline to avoid NullRef
                handler(this, new PropertyChangedEventArgs(propertyName));
                return;
            }
            app.Dispatcher.BeginInvoke(new Action(() =>
                handler(this, new PropertyChangedEventArgs(propertyName))));
        }
    }
}
