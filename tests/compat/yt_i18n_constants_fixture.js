// Temporary bring-up fixture:
// this probe used to depend on an out-of-repo file under /tmp. Keep the test
// self-contained in-tree so baseline runtime bring-up is not blocked on
// external local state. Replace with a real captured YouTube constants payload
// if/when that fixture asset is restored.
(function(g) {
  var root = g || globalThis;
  root.YT_I18N_FORMATTING_GOOG_LOCALE = "en_US";
  root.YT_I18N_FORMATTING_DATE_TIME_PATTERNS = {
    DATE_FULL: "EEEE, MMMM d, y",
    DATE_MEDIUM: "MMM d, y",
    TIME_SHORT: "h:mm a"
  };
  root.YT_I18N_FORMATTING_DATE_TIME_SYMBOLS = {
    MONTHS: ["January", "February", "March", "April"],
    SHORTMONTHS: ["Jan", "Feb", "Mar", "Apr"],
    WEEKDAYS: ["Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday"],
    SHORTWEEKDAYS: ["Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"]
  };
  root.YT_I18N_FORMATTING_RELATIVE_DATE_TIME_SYMBOLS = {
    NOW: "now",
    TODAY: "today",
    TOMORROW: "tomorrow",
    YESTERDAY: "yesterday"
  };
})(typeof globalThis !== "undefined" ? globalThis : this);
