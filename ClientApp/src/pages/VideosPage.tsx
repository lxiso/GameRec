import Card from '../components/Card';
import ScreenshotCard from '../components/ScreenshotCard';
import React, {Dispatch, SetStateAction, useEffect, useMemo, useRef, useState} from 'react';
import {VirtuosoGrid} from 'react-virtuoso';
import {postMessage} from '../helpers/messenger';
import VideoSortControls from '../components/VideoSortControls';
import SelectionBar from '../components/SelectionBar';
import {fetchAndUpdateLatestLeagueVersionIfNeeded} from '../integrations/league';
import {useTranslation} from 'react-i18next';
import {idsOf, pathsOf, useLibraryMutations} from '../helpers/libraryMutate';
import LibraryToolbar from '../components/LibraryToolbar';
import {LowDiskNotice, PreviewList} from '../components/StoragePanel';
import {useLibraryStorage} from '../helpers/libraryStorage';
import type {ProbeStatus} from '../helpers/libraryProbe';
import TimelineRail from '../components/TimelineRail';
import ImportDialog from '../components/ImportDialog';
import {
  isFiltering,
  itemToVideo,
  pruneSelection,
  rangeKeys,
  toggleKey,
  useLibraryQuery,
  selectionKey,
  LibraryFilters,
} from '../helpers/library';

interface Props {
  videoType: string;
  gameList: string[];
  game: string;
  sortBy: string;
  videos: Video[];
  size: number;
  scrollPos: number;
  setScrollPos: Dispatch<SetStateAction<number>>;
  // what the library is still making behind the list (probes, pictures)
  probe?: ProbeStatus;
}

export const VideosPage: React.FC<Props> = ({
  videoType,
  gameList,
  game,
  sortBy,
  videos: legacyVideos,
  size,
  scrollPos,
  setScrollPos,
  probe,
}) => {
  const {t} = useTranslation();
  // what is selected is a set of keys (game/file), not a position in a list: the list changes under the user (a new
  // clip, a search) and a position then points at another video
  const [selected, setSelected] = useState<Set<string>>(new Set());
  const anchor = useRef<string | null>(null);
  const [videoView, setVideoView] = useState('grid');
  const [customScrollParent, setCustomScrollParent] = useState<HTMLElement | null>(null);

  const mutations = useLibraryMutations();
  const storage = useLibraryStorage();
  const [text, setText] = useState('');
  const [favoritesOnly, setFavoritesOnly] = useState(false);
  const [month, setMonth] = useState<LibraryFilters['month']>(null);
  const [importing, setImporting] = useState(false);
  // emptying the trash or running the cleanup changes the space the warning is about
  useEffect(() => {
    if (mutations.result || storage.lastRun) storage.refresh();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [mutations.result, storage.lastRun]);
  const filters: LibraryFilters = {tab: videoType, game, sortBy, text, favoritesOnly, month};
  const filtering = isFiltering(filters);
  // the lists the application pushes are shown as they come; once the user filters, the library is asked and its answer
  // is shown. The query also runs when not filtering, for the timeline
  const library = useLibraryQuery(filters, legacyVideos, filtering ? undefined : 1);
  const videos: Video[] | null = useMemo(
    () => (filtering ? (library.loading && library.items.length === 0 ? null : library.items.map(itemToVideo)) : legacyVideos),
    [filtering, library.loading, library.items, legacyVideos],
  );

  useEffect(() => {
    if (
      videoType === 'Sessions' &&
      legacyVideos != null &&
      localStorage.getItem('videoMetadata') !== null
    ) {
      // this purges videoMetadata of sessions that do not exist anymore
      let json = localStorage.getItem('videoMetadata') || '{}';
      let videoMetadata = JSON.parse(json);
      let updatedVideoMetadata: any = {};
      legacyVideos.forEach((video) => {
        if (videoMetadata[`/${video.fileName}`] !== undefined) {
          updatedVideoMetadata[`/${video.fileName}`] = videoMetadata[`/${video.fileName}`];
        }
      });
      if (JSON.stringify(updatedVideoMetadata) === JSON.stringify({})) return;
      localStorage.setItem('videoMetadata', JSON.stringify(updatedVideoMetadata));
    }
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [legacyVideos]);

  useEffect(() => {
    const timer = setTimeout(() => {
      if (customScrollParent) customScrollParent.scrollTop = scrollPos;
    }, 69); // (?) VirtuosoGrid takes too long to populate and so we need to wait a little before we set scrollPos
    return () => clearTimeout(timer);
  }, [customScrollParent]);

  useEffect(() => {
    const hasLeagueOfLegends = legacyVideos?.some((video) => video.game === 'League of Legends');
    if (hasLeagueOfLegends) {
      fetchAndUpdateLatestLeagueVersionIfNeeded();
    }
  }, [legacyVideos]);

  // whatever is no longer in the list is no longer selected
  useEffect(() => {
    if (videos != null) setSelected((current) => pruneSelection(current, videos.map(selectionKey)));
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [videos]);

  function onVideoSelected(e: React.ChangeEvent<HTMLInputElement>, video: Video) {
    const key = selectionKey(video);
    const on = (e.target as HTMLInputElement).checked;
    const shift = (e.nativeEvent as MouseEvent).shiftKey === true;
    if (shift && on && videos != null) {
      // shift-click selects everything from the last one chosen
      const range = rangeKeys(videos.map(selectionKey), anchor.current, key);
      setSelected((current) => {
        const next = new Set(current);
        range.forEach((k) => next.add(k));
        return next;
      });
    } else {
      setSelected((current) => toggleKey(current, key, on));
    }
    anchor.current = key;
  }

  // what stays where the user keeps it (a reference) is never deleted from here: it is taken out of the library, by its id,
  // and the file is not touched. The two are asked for apart, each with its own answer
  const referenceKeys = new Set((videos ?? []).filter((v) => v.external).map(selectionKey));
  const selectedReferences = (videos ?? []).filter((v) => v.external && selected.has(selectionKey(v)));

  function onVideoDelete() {
    // by identity where the library knows the media (it goes to the trash, in the recordings folder), by name only for what
    // has no id yet
    const files = (videos ?? []).filter((v) => !v.external);
    const ids = idsOf(selected, files).ids;
    const filePaths = pathsOf(selected, files);
    setSelected((current) => new Set([...current].filter((key) => referenceKeys.has(key))));
    if (ids.length > 0) mutations.mutate('trash', ids);
    if (filePaths.length > 0) postMessage('Delete', {filePaths});
  }

  function removeReferences(ids: string[]) {
    if (ids.length === 0) return;
    setSelected((current) => new Set([...current].filter((key) => !referenceKeys.has(key))));
    mutations.mutate('removeFromLibrary', ids);
  }

  function clearFilters() {
    setText('');
    setFavoritesOnly(false);
    setMonth(null);
  }

  return (
    <div className='flex flex-col h-full border-0 border-b'>
      <div className='pb-4 flex-initial border-0 border-b'>
        {videoType}
        <VideoSortControls
          gameList={gameList}
          game={game}
          sortBy={sortBy}
          size={size}
          setVideoView={setVideoView}
        />
        <LibraryToolbar
          text={text}
          favoritesOnly={favoritesOnly}
          filtering={filtering}
          onText={setText}
          onFavoritesOnly={setFavoritesOnly}
          onClear={clearFilters}
          onImport={() => setImporting(true)}
        />
        {probe && probe.pending > 0 && (
          <div role='status' className='text-sm text-gray-500'>
            {t(probe.paused ? 'libraryProbePaused' : 'libraryProbeWorking', {count: probe.pending})}
          </div>
        )}
        {storage.info && (
          <LowDiskNotice
            lowDisk={storage.info.overview.lowDisk}
            freeAfterEmptyingTrash={storage.info.overview.freeAfterEmptyingTrash}
            trashBytes={storage.info.overview.trash.bytes}
            trashItems={storage.info.overview.trash.items}
            busy={mutations.busy}
            onPreview={storage.requestPreview}
            onEmptyTrash={() => mutations.mutate('emptyTrash', [])}
            onOpenSettings={() => {
              window.location.hash = '#/settings/storage';
            }}
          />
        )}
        {storage.preview && (
          <PreviewList preview={storage.preview} running={storage.running} onRun={storage.run} onCancel={storage.dismissPreview} />
        )}
        {storage.lastRun && (
          <div role='status' className='text-sm'>
            {t('storageRunResult', {
              trashed: storage.lastRun.trashed,
              deleted: storage.lastRun.deleted,
              purged: storage.lastRun.purged,
              failed: storage.lastRun.failed.length,
            })}
          </div>
        )}
        {importing && <ImportDialog games={gameList} onClose={() => setImporting(false)} />}
        <TimelineRail years={library.facets?.years} selected={month} onSelect={setMonth} />
        {(selected.size > 0 || mutations.busy || mutations.result) && (
          <SelectionBar
            length={selected.size}
            selectAll={() => setSelected(new Set((videos ?? []).map(selectionKey)))}
            unSelectAll={() => setSelected(new Set())}
            deleteSelected={() => onVideoDelete()}
            referenceCount={selectedReferences.length}
            onRemoveReferences={() => removeReferences(selectedReferences.map((v) => v.id!).filter(Boolean))}
            onFavorite={(value) => mutations.mutate(value ? 'favorite' : 'unfavorite', idsOf(selected, videos ?? []).ids)}
            onAddTag={(tag) => mutations.mutate('tagAdd', idsOf(selected, videos ?? []).ids, {tag})}
            busy={mutations.busy}
            progress={mutations.progress}
            result={mutations.result}
            onUndo={mutations.undo}
            onRetry={mutations.retryFailed}
            onDismiss={mutations.dismiss}
          />
        )}
      </div>

      {videos != null && videos.length === 0 && filtering && (
        <div className='flex flex-col items-center justify-center h-full gap-2' role='status'>
          <span>{text.trim() !== '' ? t('libraryNoResults', {text: text.trim()}) : t('libraryNoResultsFilters')}</span>
          <button type='button' className='underline' onClick={clearFilters}>
            {t('libraryClearFilters')}
          </button>
        </div>
      )}

      {videos != null ? (
        <div
          ref={setCustomScrollParent}
          onScroll={(e) => setScrollPos((e.target as HTMLElement).scrollTop)}
          className='-ml-1 pl-1 h-full overflow-y-auto'
        >
          <VirtuosoGrid
            //@ts-ignore
            customScrollParent={customScrollParent}
            totalCount={videos.length}
            endReached={() => filtering && library.loadMore()}
            overscan={4}
            listClassName={
              videoView === 'grid'
                ? 'gap-x-8 grid grid-flow-row sm:grid-cols-2 md:grid-cols-3 xl:grid-cols-4 2xl:grid-cols-5 pr-8'
                : 'gap-x-8 grid grid-flow-row grid-cols-1 pr-8' // TODO, make this look better
            }
            itemClassName={'shadow-lg h-90 md:w-auto cursor-pointer m-auto my-4'}
            itemContent={(index) =>
              videoType === 'Screenshots' ? (
                <ScreenshotCard
                  key={videos[index].fileName}
                  game={videos[index].game}
                  fileName={videos[index].fileName}
                  folder={videos[index].folder}
                  thumb={videos[index].thumbnail}
                  date={videos[index].date}
                  size={videos[index].size}
                  width={videos[index].metadata.screenshot?.width}
                  height={videos[index].metadata.screenshot?.height}
                  checked={selected.has(selectionKey(videos[index]))}
                  onChange={(e) => onVideoSelected(e, videos[index])}
                />
              ) : (
              <Card
                key={videos[index].fileName}
                game={videos[index].game}
                video={videos[index].fileName}
                videoType={videoType}
                folder={videos[index].folder}
                date={videos[index].date}
                size={videos[index].size}
                duration={videos[index].metadata.duration}
                kills={
                  videos[index].metadata.kills !== undefined
                    ? videos[index].metadata.kills
                    : undefined
                }
                assists={
                  videos[index].metadata.assists !== undefined
                    ? videos[index].metadata.assists
                    : undefined
                }
                deaths={
                  videos[index].metadata.deaths !== undefined
                    ? videos[index].metadata.deaths
                    : undefined
                }
                champion={
                  videos[index].metadata.champion !== undefined
                    ? videos[index].metadata.champion
                    : undefined
                }
                win={
                  videos[index].metadata.win !== undefined ? videos[index].metadata.win : undefined
                }
                thumb={videos[index].thumbnail}
                id={videos[index].id}
                external={videos[index].external}
                imported={videos[index].imported}
                mediaUrl={videos[index].mediaUrl}
                thumbUrl={videos[index].thumbUrl}
                onRemoveReference={() => removeReferences(videos[index].id ? [videos[index].id!] : [])}
                autoClip={videos[index].metadata.autoClip}
                clipInfo={videos[index].metadata.clip}
                checked={selected.has(selectionKey(videos[index]))}
                favorite={videos[index].favorite}
                onChange={(e) => onVideoSelected(e, videos[index])}
              />
              )
            }
          />
        </div>
      ) : (
        // loading spinner
        <div className='flex items-center justify-center h-full'>
          <svg
            className='animate-spin w-20 h-20'
            xmlns='http://www.w3.org/2000/svg'
            width='16'
            height='16'
            fill='currentColor'
            viewBox='0 0 16 16'
          >
            <path d='M11.534 7h3.932a.25.25 0 0 1 .192.41l-1.966 2.36a.25.25 0 0 1-.384 0l-1.966-2.36a.25.25 0 0 1 .192-.41zm-11 2h3.932a.25.25 0 0 0 .192-.41L2.692 6.23a.25.25 0 0 0-.384 0L.342 8.59A.25.25 0 0 0 .534 9z'></path>
            <path
              fillRule='evenodd'
              d='M8 3c-1.552 0-2.94.707-3.857 1.818a.5.5 0 1 1-.771-.636A6.002 6.002 0 0 1 13.917 7H12.9A5.002 5.002 0 0 0 8 3zM3.1 9a5.002 5.002 0 0 0 8.757 2.182.5.5 0 1 1 .771.636A6.002 6.002 0 0 1 2.083 9H3.1z'
            ></path>
          </svg>
        </div>
      )}
    </div>
  );
};

export default VideosPage;
