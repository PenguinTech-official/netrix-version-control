namespace Netrix.Devices.Alarm.Texecom;

/// <summary>Names for Texecom zone types, log events and log groups.</summary>
public static class TexecomCodes
{
    private static readonly string[] ZoneTypes =
    [
        "Not used", "Entry/Exit 1", "Entry/Exit 2", "Interior", "Perimeter", "24hr Audible", "24hr Silent", "Audible PA", "Silent PA",
        "Fire", "Medical", "24hr Gas", "Auxiliary", "24hr Tamper", "Exit Terminator", "Keyswitch (momentary)", "Keyswitch (latching)",
        "Security Key", "Omit Key", "Custom Alarm", "Confirmed PA Audible", "Confirmed PA Silent",
    ];

    public static string ZoneType(int type) => type >= 0 && type < ZoneTypes.Length ? ZoneTypes[type] : $"Type {type}";

    private static readonly string[] LogEvents =
    [
        "", "Entry/Exit 1", "Entry/Exit 2", "Interior", "Perimeter", "24hr Audible", "24hr Silent", "Audible PA", "Silent PA", "Fire Alarm",
        "Medical", "24hr Gas Alarm", "Auxiliary Alarm", "24hr Tamper Alarm", "Exit Terminator", "Keyswitch (momentary)", "Keyswitch (latching)",
        "Security Key", "Omit Key", "Custom Alarm", "Confirmed PA Audible", "Confirmed PA Silent", "Keypad Medical", "Keypad Fire",
        "Keypad Audible PA", "Keypad Silent PA", "Duress Code Alarm", "Alarm Active", "Bell Active", "Re-arm", "Verified Cross Zone Alarm",
        "User Code", "Exit Started", "Exit Error (arming failed)", "Entry Started", "Part Arm Suite", "Armed with Line Fault",
        "Open/Close (away armed)", "Part Armed", "Auto Open/Close", "Auto Arm Deferred", "Open After Alarm", "Remote Open/Close", "Quick Arm",
        "Recent Closing", "Reset After Alarm", "Power O/P Fault", "AC Fail", "Low Battery", "System Power Up", "Mains Over Voltage",
        "Telephone Line Fault", "Fail to Communicate", "Download Start", "Download End", "Log Capacity Alert (80%)", "Date Changed",
        "Time Changed", "Installer Programming Start", "Installer Programming End", "Panel Box Tamper", "Bell Tamper", "Auxiliary Tamper",
        "Expander Tamper", "Keypad Tamper", "Expander Trouble", "Remote Keypad Trouble", "Fire Zone Tamper", "Zone Tamper", "Keypad Lockout",
        "Code Tamper Alarm", "Soak Test Alarm", "Manual Test Transmission", "Automatic Test Transmission", "User Walk Test Start/End",
        "NVM Defaults Loaded", "First Knock", "Door Access", "Part Arm 1", "Part Arm 2", "Part Arm 3", "Auto Arming Started",
        "Confirmed Alarm", "Prox Tag", "Access Code Changed/Deleted", "Arm Failed", "Log Cleared", "iD Loop Shorted", "Communication Port",
        "TAG System Exit (batt OK)", "TAG System Exit (batt LOW)", "TAG System Entry (batt OK)", "TAG System Entry (batt LOW)",
        "Microphone Activated", "AV Cleared Down", "Monitored Alarm", "Expander Low Voltage", "Supervision Fault", "PA from Remote FOB",
        "RF Device Low Battery", "Site Data Changed", "Radio Jamming", "Test Call Passed", "Test Call Failed", "Zone Fault", "Zone Masked",
        "Faults Overridden", "PSU AC Fail", "PSU Battery Fail", "PSU Low Output Fail", "PSU Tamper", "Door Access", "CIE Reset",
        "Remote Command", "User Added", "User Deleted", "Confirmed PA", "User Acknowledged", "Power Unit Failure", "Battery Charger Fault",
        "Confirmed Intruder", "GSM Tamper", "Radio Config Failure",
    ];

    public static string LogEvent(int type) => type > 0 && type < LogEvents.Length ? LogEvents[type] : $"Event {type}";

    private static readonly string[] Groups =
    [
        "", "Priority alarm", "Priority alarm restore", "Alarm", "Restore", "Open", "Close", "Omitted", "Reinstated", "Maintenance alarm",
        "Maintenance restore", "Tamper", "Tamper restore", "Test start", "Test end", "Disarmed", "Armed", "Tested", "Started", "Ended",
        "Fault", "Omitted", "Reinstated", "Stopped", "Start", "Deleted", "Active", "", "Changed", "Low battery", "Radio", "Deactivated",
        "Added", "Bad action", "PA timer reset", "PA zone lockout",
    ];

    public static string Group(int group) => group >= 0 && group < Groups.Length ? Groups[group] : "";

    public static string Area(AreaCondition state) => state switch
    {
        AreaCondition.Disarmed => "Disarmed",
        AreaCondition.InExit => "Exit timer",
        AreaCondition.InEntry => "Entry timer",
        AreaCondition.Armed => "Armed",
        AreaCondition.PartArmed => "Part armed",
        AreaCondition.PartArmed1 => "Part armed 1",
        AreaCondition.PartArmed2 => "Part armed 2",
        AreaCondition.PartArmed3 => "Part armed 3",
        AreaCondition.InAlarm => "IN ALARM",
        _ => "Unknown",
    };
}
