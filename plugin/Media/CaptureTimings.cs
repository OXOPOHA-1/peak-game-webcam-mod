namespace PeakWebcam.Media
{
    // CaptureService thresholds in seconds. The plugin uses the defaults; tests inject short ones.
    public sealed class CaptureTimings
    {
        public double Stall = 5;              // running camera delivered nothing for this long -> attempt failed
        public double FirstFrame = 15;        // physical camera opened but no first frame
        public double VirtualFirstFrame = 7;  // same for virtual cameras (OBS etc.)
        public double ModeProbeDelay = 0.4;   // pause before trying the other capture mode of a device
        public double ReopenSettle = 0.8;     // pause before reopening a just-released device once more ("Could not run graph")
        public double RetryDelay = 1.5;       // pause before a retry inside the attempt budget
        public double HealthyReset = 30;      // a run this long refills the attempt budget
        public double BackgroundRetry = 30;   // interval of background retries after a final error
        public double BackgroundWindow = 600; // background retries stop this long after the final error
        public double SupervisorPoll = 0.1;   // watchdog period; encoder output also wakes the supervisor
        public int MaxAttempts = 3;
    }
}
