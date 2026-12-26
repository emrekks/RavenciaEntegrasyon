// For the simulator job, before the script of the job itself: the page stands still. A hosted runner has no graphics card for the
// simulator, and iOS draws the keyboard's glass again for every frame of the moving sign-in page: pictures took minutes.
// A constructed style sheet, because the panel's CSP refuses an added <style>.
(() => {
  const still = new CSSStyleSheet()
  still.replaceSync('*, *::before, *::after { animation: none !important; transition: none !important } svg:has(animateMotion) { display: none !important }')
  document.adoptedStyleSheets = [...document.adoptedStyleSheets, still]
})();
