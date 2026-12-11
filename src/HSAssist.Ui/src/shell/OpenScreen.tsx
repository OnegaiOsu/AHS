import { useState } from 'react'
import type { SavedProject } from '../api'

/** The start screen: import a song (path, Browse, or drop) or reopen a saved project. */
export function OpenScreen({ projects, onImport, onBrowse, onDrop, onOpen }: {
  projects: SavedProject[]
  onImport: (path: string) => void
  onBrowse: () => void
  onDrop: (files: FileList) => void
  onOpen: (project: SavedProject) => void
}) {
  const [dragging, setDragging] = useState(false)
  const [path, setPath] = useState('')
  return (
    <div className={`open ${dragging ? 'drag' : ''}`}
         onDragOver={e => { e.preventDefault(); setDragging(true) }}
         onDragLeave={() => setDragging(false)}
         onDrop={e => { e.preventDefault(); setDragging(false); onDrop(e.dataTransfer.files) }}>
      <h2>New project</h2>
      <p className="dim">Paste the full path of a FLAC, MP3, WAV or OGG file. HSAssist copies it into its own project folder;
        your file stays where it is. The first time a song is used its drums are separated (about 1.5 minutes);
        another project of the same song reuses that work.</p>
      <div className="row">
        <input type="text" value={path} placeholder="D:\Music\song.flac" onChange={e => setPath(e.target.value)}
               onKeyDown={e => e.key === 'Enter' && path && onImport(path)} />
        <button className="primary" disabled={!path} onClick={() => onImport(path)}>Import</button>
        <button onClick={onBrowse}>Browse…</button>
        <input id="browse-file" type="file" accept=".flac,.mp3,.wav,.ogg,.m4a,.aac,audio/*" hidden
               onChange={e => { if (e.target.files) onDrop(e.target.files); e.target.value = '' }} />
      </div>
      <div className="drop-zone">Or drop a FLAC, MP3, WAV or OGG file here</div>
      {projects.length > 0 && <>
        <h3>Projects</h3>
        {projects.map(p => (
          <button key={p.folder} className="project" onClick={() => onOpen(p)} title={p.source ?? p.song}>
            <b>{p.name}</b>
            <span className="dim"> · {p.instruments ? `${p.instruments.length} instrument${p.instruments.length === 1 ? '' : 's'}` : 'all lanes'}
              {' '}· saved {new Date(p.saved).toLocaleString()}</span>
          </button>
        ))}
      </>}
    </div>
  )
}
