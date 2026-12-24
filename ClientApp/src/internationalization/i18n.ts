import i18n from 'i18next';
import XHR from 'i18next-http-backend';
import { initReactI18next } from 'react-i18next';
import * as locales from './locales';

const options = {
  order: ['querystring', 'navigator'],
  lookupQuerystring: 'lng',
};

type Translation = { [key: string]: string };

type Translations = {
  [key: string]: { translation: Translation };
};

// each by its own name, to be found by who does not read the current one
export const languages = [
  {code: 'en', name: 'English'},
  {code: 'de', name: 'Deutsch'},
  {code: 'es', name: 'Español'},
  {code: 'fr', name: 'Français'},
  {code: 'it', name: 'Italiano'},
  {code: 'pt', name: 'Português'},
  {code: 'ru', name: 'Русский'},
];

const typedTranslations: Translations = locales;

const resources: Translations = Object.keys(typedTranslations).reduce((acc, key) => {
  acc[key] = typedTranslations[key];
  return acc;
}, {} as Translations);

i18n
  .use(XHR)
  .use(initReactI18next)
  .init({
    debug: false,
    lng: 'en',
    fallbackLng: 'en',
    interpolation: {
      escapeValue: false,
    },
    detection: options,
    resources: resources,
  });

export default i18n;
