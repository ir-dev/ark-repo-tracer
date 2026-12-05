// Runs before first paint so a chosen theme never flashes the other one.
(function () {
  try {
    var t = localStorage.getItem("ark-theme");
    if (t === "light" || t === "dark") document.documentElement.setAttribute("data-theme", t);
  } catch (e) { /* storage unavailable: follow the system */ }
})();
