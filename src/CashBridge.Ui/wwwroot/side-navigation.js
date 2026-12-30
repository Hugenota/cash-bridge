// The browser opens and closes the menu of SideNavigationLayout. This closes it where the browser cannot know that it
// is no longer needed. The listeners are on the document, because Blazor creates the menu again when the page is live.
const menuOf = element => element?.closest?.('#side-navigation:popover-open');

document.addEventListener('click', event => {
  if (event.target.closest('a')) {
    menuOf(event.target)?.hidePopover();
  }
});

// The page behind the menu is covered, so the focus must not go there while the menu is open.
document.addEventListener('focusout', event => {
  const menu = menuOf(event.target);
  if (menu && event.relatedTarget && !menu.contains(event.relatedTarget)) {
    menu.hidePopover();
  }
});

// Esc returns the focus to the button that opened the menu, but a click next to the menu leaves it nowhere.
document.addEventListener('toggle', event => {
  if (event.target.id === 'side-navigation' && event.newState === 'closed' && document.activeElement === document.body) {
    document.querySelector('.top-bar [popovertarget]')?.focus();
  }
}, true);

// In a wide window the navigation is a part of the page.
matchMedia('(width >= 56.25rem)').addEventListener('change', () => {
  const menu = document.querySelector('#side-navigation:popover-open');
  menu?.hidePopover();
});
