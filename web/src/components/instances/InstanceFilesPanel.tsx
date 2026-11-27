import React, { useCallback, useEffect, useState } from 'react';
import {
  ChevronRight,
  FileText,
  Folder,
  FolderUp,
  Plus,
  RefreshCw,
  Save,
  Search,
  X,
} from 'lucide-react';
import { api, ApiError } from '@/api/client';
import { useToast } from '@/contexts/ToastContext';
import { Button, Input, Textarea } from '@/components/ui';
import { cn, decodeUtf8Base64, encodeUtf8Base64, formatBytes } from '@/lib/format';
import type { FileEntryResponse, FileSearchMatchResponse } from '@/types/api';

export function InstanceFilesPanel({ instanceId }: { instanceId: string }) {
  const toast = useToast();
  const [currentPath, setCurrentPath] = useState('/');
  const [entries, setEntries] = useState<FileEntryResponse[]>([]);
  const [loadingDir, setLoadingDir] = useState(false);

  const [selectedFile, setSelectedFile] = useState<string | null>(null);
  const [fileContent, setFileContent] = useState('');
  const [originalContent, setOriginalContent] = useState('');
  const [loadingFile, setLoadingFile] = useState(false);
  const [savingFile, setSavingFile] = useState(false);

  const [creatingFile, setCreatingFile] = useState(false);
  const [newFilePath, setNewFilePath] = useState('');

  // Search state
  const [searchOpen, setSearchOpen] = useState(false);
  const [namePattern, setNamePattern] = useState('');
  const [contentPattern, setContentPattern] = useState('');
  const [searching, setSearching] = useState(false);
  const [matches, setMatches] = useState<FileSearchMatchResponse[] | null>(null);

  const loadDirectory = useCallback(
    async (path: string) => {
      setLoadingDir(true);
      try {
        const res = await api.listInstanceFiles(instanceId, path);
        setCurrentPath(res.path || path);
        const sorted = [...(res.entries ?? [])].sort((a, b) => {
          if (a.isDirectory !== b.isDirectory) return a.isDirectory ? -1 : 1;
          return a.name.localeCompare(b.name);
        });
        setEntries(sorted);
      } catch (err) {
        toast.error('Failed to list directory', err instanceof ApiError ? err.message : undefined);
      } finally {
        setLoadingDir(false);
      }
    },
    [instanceId, toast]
  );

  useEffect(() => {
    setSelectedFile(null);
    setFileContent('');
    setOriginalContent('');
    setMatches(null);
    void loadDirectory('/');
  }, [instanceId, loadDirectory]);

  const openFile = async (path: string) => {
    setLoadingFile(true);
    setSelectedFile(path);
    try {
      const res = await api.readInstanceFile(instanceId, path);
      const decoded = decodeUtf8Base64(res.contentBase64);
      setFileContent(decoded);
      setOriginalContent(decoded);
    } catch (err) {
      toast.error('Failed to read file', err instanceof ApiError ? err.message : undefined);
      setFileContent('');
      setOriginalContent('');
    } finally {
      setLoadingFile(false);
    }
  };

  const handleSave = async () => {
    if (!selectedFile) return;
    setSavingFile(true);
    try {
      await api.writeInstanceFile(instanceId, {
        path: selectedFile,
        contentBase64: encodeUtf8Base64(fileContent),
      });
      setOriginalContent(fileContent);
      toast.success('File saved', selectedFile);
      void loadDirectory(currentPath);
    } catch (err) {
      toast.error('Failed to save file', err instanceof ApiError ? err.message : undefined);
    } finally {
      setSavingFile(false);
    }
  };

  const handleCreateFile = async (e: React.FormEvent) => {
    e.preventDefault();
    const target = newFilePath.trim();
    if (!target) return;
    const normalized = target.startsWith('/')
      ? target
      : `${currentPath === '/' ? '' : currentPath}/${target}`;
    setSavingFile(true);
    try {
      await api.writeInstanceFile(instanceId, {
        path: normalized,
        contentBase64: '',
      });
      setCreatingFile(false);
      setNewFilePath('');
      toast.success('File created', normalized);
      await loadDirectory(currentPath);
      await openFile(normalized);
    } catch (err) {
      toast.error('Failed to create file', err instanceof ApiError ? err.message : undefined);
    } finally {
      setSavingFile(false);
    }
  };

  const handleSearch = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!namePattern.trim() && !contentPattern.trim()) return;
    setSearching(true);
    try {
      const res = await api.searchInstanceFiles(instanceId, {
        rootPath: currentPath || '/',
        namePattern: namePattern.trim() || undefined,
        contentPattern: contentPattern.trim() || undefined,
        maxResults: 100,
      });
      setMatches(res.matches ?? []);
    } catch (err) {
      toast.error('Search failed', err instanceof ApiError ? err.message : undefined);
    } finally {
      setSearching(false);
    }
  };

  const goUp = () => {
    if (currentPath === '/' || !currentPath) return;
    const parts = currentPath.split('/').filter(Boolean);
    parts.pop();
    void loadDirectory(parts.length === 0 ? '/' : `/${parts.join('/')}`);
  };

  const breadcrumbs = currentPath.split('/').filter(Boolean);
  const isDirty = selectedFile !== null && fileContent !== originalContent;

  return (
    <div className="flex h-full flex-col gap-3">
      {/* Toolbar */}
      <div className="flex flex-wrap items-center justify-between gap-2">
        <div className="flex flex-wrap items-center gap-1 rounded-lg border border-zinc-200 bg-zinc-50 px-2 py-1 font-mono text-xs dark:border-zinc-800 dark:bg-zinc-900">
          <button
            type="button"
            onClick={() => void loadDirectory('/')}
            className="rounded px-1.5 py-0.5 text-zinc-600 hover:bg-zinc-200 dark:text-zinc-300 dark:hover:bg-zinc-800 cursor-pointer"
          >
            /
          </button>
          {breadcrumbs.map((seg, idx) => {
            const full = `/${breadcrumbs.slice(0, idx + 1).join('/')}`;
            return (
              <React.Fragment key={full}>
                <ChevronRight className="h-3 w-3 text-zinc-400" />
                <button
                  type="button"
                  onClick={() => void loadDirectory(full)}
                  className="rounded px-1.5 py-0.5 text-zinc-700 hover:bg-zinc-200 dark:text-zinc-200 dark:hover:bg-zinc-800 cursor-pointer"
                >
                  {seg}
                </button>
              </React.Fragment>
            );
          })}
        </div>

        <div className="flex items-center gap-1.5">
          <Button size="xs" variant="secondary" onClick={goUp} disabled={currentPath === '/'}>
            <FolderUp className="h-3.5 w-3.5" />
            Up
          </Button>
          <Button
            size="xs"
            variant={searchOpen ? 'primary' : 'secondary'}
            onClick={() => setSearchOpen((v) => !v)}
          >
            <Search className="h-3.5 w-3.5" />
            Search
          </Button>
          <Button
            size="xs"
            variant="secondary"
            onClick={() => {
              setCreatingFile((v) => !v);
              setNewFilePath('');
            }}
          >
            <Plus className="h-3.5 w-3.5" />
            New File
          </Button>
          <Button
            size="xs"
            variant="ghost"
            onClick={() => void loadDirectory(currentPath)}
            loading={loadingDir}
          >
            <RefreshCw className="h-3.5 w-3.5" />
          </Button>
        </div>
      </div>

      {/* Create File Inline Bar */}
      {creatingFile && (
        <form
          onSubmit={handleCreateFile}
          className="flex items-center gap-2 rounded-lg border border-sky-500/30 bg-sky-500/5 p-2"
        >
          <Input
            autoFocus
            value={newFilePath}
            onChange={(e) => setNewFilePath(e.target.value)}
            placeholder={`File name or absolute path (relative to ${currentPath})`}
            className="font-mono text-xs"
          />
          <Button size="sm" variant="primary" type="submit" loading={savingFile}>
            Create
          </Button>
          <Button size="sm" variant="ghost" onClick={() => setCreatingFile(false)}>
            <X className="h-3.5 w-3.5" />
          </Button>
        </form>
      )}

      {/* Search Bar */}
      {searchOpen && (
        <form
          onSubmit={handleSearch}
          className="space-y-2 rounded-xl border border-zinc-200 bg-zinc-50/80 p-3 dark:border-zinc-800 dark:bg-zinc-900/70"
        >
          <div className="grid grid-cols-1 gap-2 sm:grid-cols-2">
            <Input
              value={namePattern}
              onChange={(e) => setNamePattern(e.target.value)}
              placeholder="Filename glob/pattern (e.g. *.html, *.json)"
              className="font-mono text-xs"
            />
            <Input
              value={contentPattern}
              onChange={(e) => setContentPattern(e.target.value)}
              placeholder="Content text/regex search..."
              className="font-mono text-xs"
            />
          </div>
          <div className="flex items-center justify-between">
            <span className="text-[11px] text-zinc-500">
              Searching inside <code className="font-mono">{currentPath}</code>
            </span>
            <div className="flex items-center gap-1.5">
              {matches !== null && (
                <Button size="xs" variant="ghost" onClick={() => setMatches(null)}>
                  Clear results
                </Button>
              )}
              <Button
                size="xs"
                variant="primary"
                type="submit"
                loading={searching}
                disabled={!namePattern.trim() && !contentPattern.trim()}
              >
                <Search className="h-3.5 w-3.5" />
                Run Search
              </Button>
            </div>
          </div>

          {matches !== null && (
            <div className="max-h-44 overflow-y-auto rounded-lg border border-zinc-200 bg-white dark:border-zinc-800 dark:bg-zinc-950">
              {matches.length === 0 ? (
                <div className="px-3 py-4 text-center text-xs text-zinc-500">No matches found.</div>
              ) : (
                <div className="divide-y divide-zinc-100 dark:divide-zinc-800/80">
                  {matches.map((m, idx) => (
                    <button
                      key={`${m.path}-${m.lineNumber ?? idx}`}
                      type="button"
                      onClick={() => void openFile(m.path)}
                      className="flex w-full flex-col gap-0.5 px-3 py-2 text-left transition-colors hover:bg-sky-500/5 cursor-pointer"
                    >
                      <div className="flex items-center gap-2 font-mono text-xs font-medium text-sky-600 dark:text-sky-400">
                        <span className="truncate">{m.path}</span>
                        {m.lineNumber != null && (
                          <span className="shrink-0 text-[10px] text-zinc-500">L{m.lineNumber}</span>
                        )}
                      </div>
                      {m.lineText && (
                        <div className="truncate font-mono text-[11px] text-zinc-500 dark:text-zinc-400">
                          {m.lineText}
                        </div>
                      )}
                    </button>
                  ))}
                </div>
              )}
            </div>
          )}
        </form>
      )}

      {/* Main Split Pane */}
      <div className="grid min-h-[380px] flex-1 grid-cols-1 gap-3 md:grid-cols-5">
        {/* Directory List */}
        <div className="flex flex-col overflow-hidden rounded-xl border border-zinc-200 bg-white md:col-span-2 dark:border-zinc-800 dark:bg-zinc-950/60">
          <div className="border-b border-zinc-200 px-3 py-2 text-[11px] font-medium uppercase tracking-wider text-zinc-500 dark:border-zinc-800">
            Entries ({entries.length})
          </div>
          <div className="flex-1 overflow-y-auto divide-y divide-zinc-100 dark:divide-zinc-800/60">
            {loadingDir && entries.length === 0 ? (
              <div className="p-6 text-center text-xs text-zinc-500">Loading directory…</div>
            ) : entries.length === 0 ? (
              <div className="p-6 text-center text-xs text-zinc-500">Empty directory</div>
            ) : (
              entries.map((entry) => {
                const isSelected = !entry.isDirectory && selectedFile === entry.path;
                return (
                  <button
                    key={entry.path}
                    type="button"
                    onClick={() =>
                      entry.isDirectory ? void loadDirectory(entry.path) : void openFile(entry.path)
                    }
                    className={cn(
                      'flex w-full items-center justify-between gap-2 px-3 py-2 text-left text-xs transition-colors cursor-pointer',
                      isSelected
                        ? 'bg-sky-500/10 text-sky-700 dark:text-sky-300'
                        : 'hover:bg-zinc-50 dark:hover:bg-zinc-900'
                    )}
                  >
                    <div className="flex min-w-0 items-center gap-2">
                      {entry.isDirectory ? (
                        <Folder className="h-3.5 w-3.5 shrink-0 text-amber-500" />
                      ) : (
                        <FileText className="h-3.5 w-3.5 shrink-0 text-zinc-400" />
                      )}
                      <span className="truncate font-mono">{entry.name}</span>
                    </div>
                    {!entry.isDirectory && (
                      <span className="shrink-0 font-mono text-[10px] text-zinc-400">
                        {formatBytes(entry.sizeBytes)}
                      </span>
                    )}
                  </button>
                );
              })
            )}
          </div>
        </div>

        {/* File Viewer / Editor */}
        <div className="flex flex-col overflow-hidden rounded-xl border border-zinc-200 bg-white md:col-span-3 dark:border-zinc-800 dark:bg-zinc-950/60">
          <div className="flex items-center justify-between gap-2 border-b border-zinc-200 px-3 py-2 dark:border-zinc-800">
            <div className="min-w-0 truncate font-mono text-xs text-zinc-700 dark:text-zinc-300">
              {selectedFile ?? 'Select a file to inspect or edit'}
              {isDirty && <span className="ml-1.5 text-amber-500">● modified</span>}
            </div>
            {selectedFile && (
              <Button
                size="xs"
                variant="primary"
                onClick={handleSave}
                loading={savingFile}
                disabled={!isDirty}
              >
                <Save className="h-3.5 w-3.5" />
                Save
              </Button>
            )}
          </div>

          {!selectedFile ? (
            <div className="flex flex-1 items-center justify-center p-6 text-xs text-zinc-500">
              Click any file on the left (or from search results) to read and edit its contents.
            </div>
          ) : loadingFile ? (
            <div className="flex flex-1 items-center justify-center p-6 text-xs text-zinc-500">
              Reading {selectedFile}…
            </div>
          ) : (
            <Textarea
              value={fileContent}
              onChange={(e) => setFileContent(e.target.value)}
              spellCheck={false}
              className="h-full min-h-[320px] flex-1 resize-none rounded-none border-0 bg-transparent font-mono text-xs leading-relaxed focus:ring-0"
            />
          )}
        </div>
      </div>
    </div>
  );
}
