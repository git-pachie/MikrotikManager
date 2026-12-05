(function () {
  var root = document.documentElement;
  var buttons = document.querySelectorAll('[data-theme]');

  function sync() {
    var t = root.getAttribute('data-bs-theme');
    buttons.forEach(function (b) {
      var selected = b.dataset.theme === t;
      b.classList.toggle('selected', selected);
      b.setAttribute('aria-pressed', String(selected));
    });
  }

  buttons.forEach(function (b) {
    b.addEventListener('click', function () {
      root.setAttribute('data-bs-theme', b.dataset.theme);
      try { localStorage.setItem('netora-theme', b.dataset.theme); } catch (e) { }
      sync();
      // Signed in: also save it to the account, so it follows the user to other browsers.
      var form = document.getElementById('themeForm');
      if (form && window.fetch) {
        var data = new FormData(form);
        data.append('theme', b.dataset.theme);
        fetch(form.action, { method: 'POST', body: data, credentials: 'same-origin' }).catch(function () { });
      }
    });
  });
  sync();

  var toggle = document.querySelector('.app-nav-toggle');
  var navigation = document.getElementById('main-navigation');
  if (toggle && navigation) {
    var layout = toggle.closest('.side-layout');
    var compact = window.matchMedia('(max-width: 900px)');

    function setNavigation(open) {
      layout.classList.toggle('navigation-open', open);
      toggle.setAttribute('aria-expanded', String(open));
      if (open) navigation.querySelector('a')?.focus();
    }

    layout.classList.add('navigation-ready');
    toggle.addEventListener('click', function () {
      setNavigation(!layout.classList.contains('navigation-open'));
    });
    compact.addEventListener('change', function () {
      if (compact.matches && navigation.contains(document.activeElement)) toggle.focus();
      setNavigation(false);
    });
    document.addEventListener('click', function (event) {
      if (layout.classList.contains('navigation-open') && !navigation.contains(event.target) && !toggle.contains(event.target)) {
        if (navigation.contains(document.activeElement)) toggle.focus();
        setNavigation(false);
      }
    });
    navigation.addEventListener('focusout', function (event) {
      if (layout.classList.contains('navigation-open') && event.relatedTarget && !navigation.contains(event.relatedTarget)) {
        setNavigation(false);
      }
    });
    layout.addEventListener('keydown', function (event) {
      if (event.key !== 'Escape') return;
      var group = event.target.closest('.nav-group[open]');
      if (group) {
        group.open = false;
        group.querySelector('summary').focus();
      } else if (layout.classList.contains('navigation-open')) {
        setNavigation(false);
        toggle.focus();
      }
    });
  }
  // <select data-autosubmit> submits its form on change (used for "Rows per page").
  document.querySelectorAll('select[data-autosubmit]').forEach(function (s) {
    s.addEventListener('change', function () { if (s.form) s.form.submit(); });
  });
})();

// Forms with data-confirm ask before submitting (used for deletes).
document.addEventListener('submit', function (e) {
  var form = e.target;
  if (form instanceof HTMLFormElement && form.dataset.confirm && !window.confirm(form.dataset.confirm)) e.preventDefault();
});
