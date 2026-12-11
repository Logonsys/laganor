(function () {
  var root = document.documentElement;
  var theme = 'dark';
  var preferred = (navigator.languages && navigator.languages[0]) || navigator.language || 'en';
  var language = preferred.toLowerCase().indexOf('tr') === 0 ? 'tr' : 'en';
  try {
    if (localStorage.getItem('laganor.theme') === 'light') {
      theme = 'light';
    }
    var stored = localStorage.getItem('laganor.language');
    if (stored === 'en' || stored === 'tr') {
      language = stored;
    }
  } catch (error) {
    theme = 'dark';
  }
  root.setAttribute('data-theme', theme);
  root.setAttribute('lang', language);
})();
