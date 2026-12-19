window.preferences = {
    read() {
        const dark = localStorage.theme ? localStorage.theme === 'dark' : matchMedia('(prefers-color-scheme: dark)').matches;
        const french = localStorage.lang ? localStorage.lang === 'fr' : navigator.language.startsWith('fr');
        document.documentElement.dataset.theme = dark ? 'dark' : 'light';
        document.documentElement.lang = french ? 'fr' : 'en';
        return [dark, french];
    },
    save(dark, french) {
        localStorage.theme = dark ? 'dark' : 'light';
        localStorage.lang = french ? 'fr' : 'en';
        this.read();
    }
};
window.preferences.read();
