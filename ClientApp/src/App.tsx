import { useTranslation } from 'react-i18next';

import Player from './pages/Player';
import VideosPage from './pages/VideosPage';
import { useCallback, useEffect, useState } from 'react';
import { HashRouter as Router, Route, Switch } from 'react-router-dom';
import { Editor, EditorProjects } from './pages/Editor';
import { postMessage, addEventListener, removeEventListener } from './helpers/messenger';
import ContextMenu from './components/ContextMenu';
import { useRef } from 'react';
import Settings from './pages/Settings';
import Modal from './components/Modal';
import Toast from './components/Toast';
import TopBar, { Recording } from './components/TopBar';
import i18n from './internationalization/i18n';
import { ContextMenuContext, ModalContext } from './Contexts';
import { useLibraryProbe } from './helpers/libraryProbe';
import { useLibraryChanged } from './helpers/libraryChanged';
import { acceptVideos, requestVideos } from './helpers/retrieveVideos';

function App() {
  const { t } = useTranslation();

  const [contextMenuItems, setContextMenuItems] = useState<ContextMenuItem[]>();
  const [contextMenuPosition, setContextMenuPosition] = useState<ContextMenuPosition>({
    x: -100,
    y: -100,
  });
  const contextMenuFocusEle = useRef<HTMLInputElement | null>(null);

  const [modalData, setModalData] = useState({});
  const [modalOpen, setModalOpen] = useState(false);
  const [modalConfirm, setModalConfirm] = useState(() => () => {});

  const [toastList, setToastList] = useState<ModalData[]>([]);
  const [recording, setRecording] = useState<Recording | null>(null);
  //const recentLinksEle = useRef<HTMLSelectElement | null>(null);
  const [recentLinksMenuOpen, setRecentLinksMenuOpen] = useState(false);

  const [game, setGameSort] = useState('All Games');
  const [sortBy, setTypeSort] = useState('Latest');
  const [gameList, setGameList] = useState([]);
  // @ts-ignore
  const [clips, setClips] = useState<Video[]>(null);
  const [clipTotal, setClipTotal] = useState(0);
  const [clipScroll, setClipScroll] = useState(0);
  // @ts-ignore
  const [sessions, setSessions] = useState<Video[]>(null);
  const [sessionTotal, setSessionTotal] = useState(0);
  const [sessionScroll, setSessionScroll] = useState(0);
  // screenshots of the library: only shown once there is one, since taking them is an experimental feature
  // @ts-ignore
  const [screenshots, setScreenshots] = useState<Video[]>(null);
  const [screenshotTotal, setScreenshotTotal] = useState(0);
  const [screenshotScroll, setScreenshotScroll] = useState(0);
  const [userSettings, setUserSettings] = useState<UserSettings>();
  // the probes and pictures the library makes behind the lists; when it has made something the lists are asked for again
  const probe = useLibraryProbe({ game, sortBy });
  // the items of the library changed (a watched folder brought something in, a file went missing or a folder came back): the lists
  // are asked for again wherever the user is, and the open list asks the library again
  const libraryRevision = useLibraryChanged({ game, sortBy });
  // a toast the application makes itself (not one the host sends): shown for a while, and replaced by one with the same id
  const toastTimers = useRef<Record<string, ReturnType<typeof setTimeout>>>({});
  const notify = useCallback((toast: ModalData) => {
    setToastList((arr) => {
      const next = [...arr];
      const at = next.findIndex((x) => x.id === toast.id);
      if (at === -1) next.push(toast);
      else next[at] = toast;
      return next;
    });
    const id = toast.id ?? '';
    clearTimeout(toastTimers.current[id]);
    toastTimers.current[id] = setTimeout(() => {
      delete toastTimers.current[id];
      setToastList((arr) => arr.filter((x) => x.id !== id));
    }, 8000);
  }, []);
  useEffect(() => () => Object.values(toastTimers.current).forEach(clearTimeout), []);
  // the damaged videos the user was told about: told again only when they are others (the lists are asked for again as the pictures come)
  const shownCorrupted = useRef('');

  useEffect(() => {
    if (userSettings?.generalSettings.language) {
      i18n.changeLanguage(userSettings.generalSettings.language);
    }
  }, [userSettings?.generalSettings.language]);

  const theme = userSettings?.generalSettings.theme;
  const dark =
    theme === 'Dark' ||
    (theme === 'System' && window.matchMedia('(prefers-color-scheme: dark)').matches);
  // on the page itself: the dialogs are drawn at the end of the body, outside of what App renders
  useEffect(() => {
    document.documentElement.classList.toggle('dark', dark);
  }, [dark]);

  function handleWebViewMessages(event: Event) {
    let eventData = (event as Webview2Event).data;
    if (eventData?.data === undefined) return;
    let message = eventData.message;
    let data = JSON.parse(eventData.data);

    if (data && data.title !== 'Downloading') console.log(message, data);

    switch (message) {
      case 'RetrieveVideos':
        // an answer to a request that is not the latest one is old: a newer one is on its way (or already shown); so is a push
        // that was read before the list shown, or for another game or order than the one asked for last
        if (!acceptVideos(data)) break;
        setGameSort(data.game);
        setTypeSort(data.sortBy);
        setGameList(data.games);

        setClips(data.clips);
        setSessions(data.sessions);
        setScreenshots(data.screenshots ?? []);
        setScreenshotTotal(data.screenshotsSize ?? 0);

        migrateLocalStorageBookmarks(data.sessions.concat(data.clips), data.game, data.sortBy);

        setClipTotal(data.clipsSize);
        setSessionTotal(data.sessionsSize);

        const corruptedKey = data.corrupted
          .map((v: Video) => `${v.game}/${v.fileName}`)
          .sort()
          .join('|');
        if (data.corrupted.length !== 0 && corruptedKey !== shownCorrupted.current) {
          shownCorrupted.current = corruptedKey;
          setModalData({
            title: t('componentCorruptedVideoItem01').replace('$n', data.corrupted.length),
            context: (
              <>
                <h1 className='pb-2'>{t('componentCorruptedVideoItem02')}</h1>
                <div className='max-h-16 overflow-y-auto'>
                  {data.corrupted.map((video: Video) => (
                    <div
                      className='font-semibold cursor-pointer hover:underline'
                      key={`${video.game}/${video.fileName}`}
                      onClick={() => {
                        postMessage('ShowInFolder', {
                          filePath: `${video.game}/${video.fileName}`,
                        });
                      }}
                    >
                      {video.game}/{video.fileName}
                    </div>
                  ))}
                </div>
              </>
            ),
          });
          setModalConfirm(() => () => {});
          setModalOpen(true);
        } else if (data.corrupted.length === 0) {
          shownCorrupted.current = '';
        }
        break;
      case 'DisplayModal':
        setModalData(data);
        if (data.title === 'Downloading') {
          setModalConfirm(() => () => {});
        } else if (data.icon === 'update') {
          setModalConfirm(() => () => postMessage('Restart'));
        } else setModalConfirm(() => () => {});
        setModalOpen(true);
        break;
      case 'DisplayToast':
        // sent ten times a second while a game is recorded: it is shown in the top bar, and only changes with the seconds
        if (data.id === 'Recording') {
          setRecording((now) =>
            now?.game === data.context && now?.seconds === data.progress
              ? now
              : { game: data.context, seconds: data.progress },
          );
          break;
        }
        setToastList((arr) => {
          var tl = [...arr];
          var existingIndex = tl.findIndex((toast) => toast.id === data.id);

          if (existingIndex === -1) {
            tl.push(data);
          } else {
            tl[existingIndex] = data;
          }
          return tl;
        });
        break;
      case 'DestroyToast':
        if (data.id === 'Recording') {
          setRecording(null);
          break;
        }
        setToastList((arr) => {
          var tl = [...arr];
          var existingIndex = tl.findIndex((toast) => toast.id === data.id);

          if (existingIndex !== -1) tl.splice(existingIndex, 1);
          return tl;
        });
        break;
      case 'UserSettings':
        //@ts-ignore
        document.activeElement.blur();
        setUserSettings(data);
        localStorage.setItem('availableRateControls', data.captureSettings.rateControlCache);
        localStorage.setItem(
          'availableFileFormats',
          JSON.stringify(data.captureSettings.fileFormatsCache),
        );

        break;
      default:
        break;
    }
  }

  // Bookmarks used to live in localStorage (as a percentage of the video's
  // duration); they are now stored in each video's .metadata file (in seconds).
  // This one-time migration pushes any leftover localStorage bookmarks to the
  // backend, then deletes the localStorage entry.
  function migrateLocalStorageBookmarks(videos: Video[], game: string, sortBy: string) {
    const raw = localStorage.getItem('videoMetadataBookmarks');
    if (raw === null) return;
    let migrated = false;
    try {
      const stored = JSON.parse(raw);
      Object.keys(stored).forEach((key) => {
        // keys look like "/2026_08_31_18_52_18-ses.mkv"
        const fileName = key.replace(/^\//, '');
        const video = videos.find((v) => v.fileName === fileName);
        const bookmarks = stored[key]?.bookmarks;
        if (!video || !video.metadata?.duration || !bookmarks?.length) return;
        postMessage('UpdateBookmarks', {
          videoPath: `/${video.game}/${video.fileName}`,
          merge: true,
          bookmarks: bookmarks.map((b: any) => ({
            type: b.type,
            time: (b.time / 100) * video.metadata.duration,
          })),
        });
        migrated = true;
      });
    } catch (e) {
      console.error('bookmark migration failed', e);
    }
    localStorage.removeItem('videoMetadataBookmarks');
    // refresh so the video list carries the migrated bookmarks
    if (migrated) requestVideos({ game, sortBy });
  }

  function handleMouseDown(e: MouseEvent) {
    if (recentLinksMenuOpen) {
      postMessage('HideRecentLinks');
      setRecentLinksMenuOpen(false);
    }
  }

  useEffect(() => {
    if (document.querySelector('initialized') === null) {
      var timeout = 1000;
      if (localStorage.getItem('videoMetadata') === null)
        localStorage.setItem('videoMetadata', '{}');
      if (window.chrome?.webview?.postMessage !== undefined) {
        timeout = 0;
      }
      setTimeout(function () {
        postMessage('Initialize');
        requestVideos({ game: 'All Games', sortBy: 'Latest' });

        addEventListener('message', handleWebViewMessages);
        document.body.appendChild(document.createElement('initialized'));
      }, timeout);
    }
    document.addEventListener('mousedown', handleMouseDown);
    return () => {
      if (document.querySelector('initialized') === null) {
        removeEventListener('message', handleWebViewMessages);
      }
      document.removeEventListener('mousedown', handleMouseDown);
    };
  }, [recentLinksMenuOpen]);

  // This prevents the page from turning completely white in debug environment when page is refreshed
  if (!userSettings)
    return <div style={{ backgroundColor: '#121315', height: '100vh', width: '100vw' }}></div>;

  return (
    <Router>
      <ModalContext.Provider
        value={{
          setData: (data) => {
            setModalData(data);
          },
          setOpen: (open) => {
            setModalOpen(open);
          },
          isOpen: modalOpen,
          setConfirm: (confirm) => {
            setModalConfirm(() => confirm);
          },
        }}
      >
        <ContextMenuContext.Provider
          value={{
            setItems: (items) => {
              setContextMenuItems(items);
            },
            setPosition: (position) => {
              setTimeout(() => {
                contextMenuFocusEle.current!.focus();
                setContextMenuPosition(position);
              }, 1);
            },
          }}
        >
          <div className={dark ? 'dark' : ''}>
            <Modal
              modalData={modalData}
              open={modalOpen}
              setOpen={setModalOpen}
              onConfirm={modalConfirm}
            />
            <div className='relative flex h-screen flex-col bg-ground text-ink'>
              <div className='absolute inline-block text-left dropdown' style={{ zIndex: 9999 }}>
                <input tabIndex={-1} ref={contextMenuFocusEle} className='w-0' />
                <div className='absolute -top-1/3 opacity-0 invisible dropdown-menu transition-all duration-300 transform scale-95'>
                  <ContextMenu items={contextMenuItems} position={contextMenuPosition} />
                </div>
              </div>

              <TopBar
                recording={recording}
                showScreenshots={screenshots != null && screenshots.length > 0}
                onRecentLinks={() => {
                  postMessage('ShowRecentLinks');
                  setRecentLinksMenuOpen(true);
                }}
              />
              <div
                className='pointer-events-none fixed bottom-4 right-4 flex w-80 flex-col gap-2'
                style={{ zIndex: 9998 }}
              >
                {toastList.map((toast) => (
                  <div key={toast.id} className='pointer-events-auto'>
                    <Toast
                      toastData={toast}
                      onDismiss={() => setToastList((arr) => arr.filter((x) => x.id !== toast.id))}
                    />
                  </div>
                ))}
              </div>

              <main className='min-h-0 flex-auto overflow-hidden px-8 py-6'>
                <Switch>
                  <Route exact path='/'>
                    {' '}
                    <VideosPage
                      key={'Sessions'}
                      probe={probe}
                      revision={libraryRevision}
                      notify={notify}
                      cleanup={userSettings.storageSettings?.autoManageSpace}
                      videoType={'Sessions'}
                      gameList={gameList}
                      game={game}
                      sortBy={sortBy}
                      videos={sessions}
                      size={sessionTotal}
                      scrollPos={sessionScroll}
                      setScrollPos={setSessionScroll}
                    />
                  </Route>
                  <Route exact path='/clips'>
                    {' '}
                    <VideosPage
                      key={'Clips'}
                      probe={probe}
                      revision={libraryRevision}
                      notify={notify}
                      cleanup={userSettings.storageSettings?.autoManageSpace}
                      videoType={'Clips'}
                      gameList={gameList}
                      game={game}
                      sortBy={sortBy}
                      videos={clips}
                      size={clipTotal}
                      scrollPos={clipScroll}
                      setScrollPos={setClipScroll}
                    />
                  </Route>
                  <Route exact path='/screenshots'>
                    {' '}
                    <VideosPage
                      key={'Screenshots'}
                      probe={probe}
                      revision={libraryRevision}
                      notify={notify}
                      cleanup={userSettings.storageSettings?.autoManageSpace}
                      videoType={'Screenshots'}
                      gameList={gameList}
                      game={game}
                      sortBy={sortBy}
                      videos={screenshots}
                      size={screenshotTotal}
                      scrollPos={screenshotScroll}
                      setScrollPos={setScreenshotScroll}
                    />
                  </Route>
                  {/* <Route exact path="/uploads">  <VideosPage key={"Uploads"} videoType={"Uploads"} gameList={gameList} game={game} sortBy={sortBy} videos={clips} size={clipTotal}/></Route> */}
                  <Route exact path='/settings/:page'>
                    {' '}
                    <Settings userSettings={userSettings} setUserSettings={setUserSettings} />
                  </Route>
                  <Route exact path='/editor'>
                    <EditorProjects />
                  </Route>
                  <Route
                    exact
                    path='/editor/:id'
                    render={({ match }) => (
                      <Editor key={match.params.id} revision={libraryRevision} />
                    )}
                  />
                  <Route exact path='/player/:game/:video/:videoType'>
                    <Player videos={sessions != null ? sessions.concat(clips) : []} />
                  </Route>
                </Switch>
              </main>
            </div>
          </div>
        </ContextMenuContext.Provider>
      </ModalContext.Provider>
    </Router>
  );
}

export default App;
