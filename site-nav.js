(() => {
  if (new URLSearchParams(window.location.search).get('embedded') === '1') return;

  const currentPath = window.location.pathname.replace(/\/+$/, '') || '/GimkitWeb';
  const navItems = [
    { label: 'Home', href: '/GimkitWeb/', path: '/GimkitWeb' },
    { label: 'Voting', href: '/GimkitWeb/votes/', path: '/GimkitWeb/votes' },
    { label: 'Scoreboard', href: '/GimkitWeb/scoreboard/', path: '/GimkitWeb/scoreboard' },
    { label: 'News', href: '/GimkitWeb/news/', path: '/GimkitWeb/news' },
    { label: 'App', href: '/GimkitWeb/app/', path: '/GimkitWeb/app' },
    { label: 'Settings', href: '/GimkitWeb/settings/', path: '/GimkitWeb/settings' },
    { label: 'Admin', href: '/GimkitWeb/admin/', path: '/GimkitWeb/admin', adminOnly: true },
    { label: 'Owner', href: '/GimkitWeb/owner/', path: '/GimkitWeb/owner', ownerOnly: true }
  ];

  const sidebar = document.createElement('aside');
  sidebar.id = 'siteSidebar';
  sidebar.setAttribute('aria-label', 'Site navigation');

  const heading = document.createElement('h2');
  heading.textContent = 'Gimkit Community';

  const nav = document.createElement('nav');
  navItems.forEach(item => {
    const link = document.createElement('a');
    link.href = item.href;
    link.textContent = item.label;
    if (item.adminOnly) {
      link.id = 'siteAdminLink';
      link.hidden = true;
    }
    if (item.ownerOnly) {
      link.id = 'siteOwnerLink';
      link.hidden = true;
    }
    if (currentPath === item.path) {
      link.setAttribute('aria-current', 'page');
    }
    nav.appendChild(link);
  });

  sidebar.append(heading, nav);
  document.body.prepend(sidebar);

  if (!window.firebase || !firebase.apps.length || !firebase.auth) return;

  let authSequence = 0;
  firebase.auth().onAuthStateChanged(user => {
    const sequence = ++authSequence;
    const adminLink = document.getElementById('siteAdminLink');
    const ownerLink = document.getElementById('siteOwnerLink');
    const isOwner = Boolean(
      user &&
      !user.isAnonymous &&
      user.emailVerified &&
      user.email &&
      ['jonathandacube@gmail.com', 'jonathanlam0820@gmail.com'].includes(user.email.toLowerCase())
    );
    if (ownerLink) ownerLink.hidden = !isOwner;
    if (adminLink) adminLink.hidden = true;
    if (!user || user.isAnonymous || !user.emailVerified || !user.email || isOwner) return;

    firebase.database().ref(`admins/${user.uid}`).once('value')
      .then(snapshot => {
        const admin = snapshot.val();
        if (sequence === authSequence && firebase.auth().currentUser &&
            firebase.auth().currentUser.uid === user.uid && adminLink) {
          const authorized = Boolean(admin && admin.email === user.email.toLowerCase());
          const isAdminOwner = authorized && admin.owner === true;
          adminLink.hidden = !authorized || isAdminOwner;
          if (ownerLink) ownerLink.hidden = !isAdminOwner;
        }
      })
      .catch(error => {
        console.error('Could not determine admin navigation access:', error);
      });
  }, error => {
    console.error('Could not determine admin navigation access:', error);
  });
})();
