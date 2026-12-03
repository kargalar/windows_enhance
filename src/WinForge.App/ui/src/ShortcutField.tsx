import { useEffect, useRef, useState } from 'react';
import { t } from './localization';

let nextCaptureId = 0;

const keys: Record<string, string> = {
  Minus: 'OemMinus', Equal: 'OemPlus', Comma: 'OemComma', Period: 'OemPeriod',
  Semicolon: 'OemSemicolon', Quote: 'OemQuotes', Slash: 'OemQuestion',
  Backslash: 'OemPipe', IntlBackslash: 'OemBackslash', Backquote: 'OemTilde',
  BracketLeft: 'OemOpenBrackets', BracketRight: 'OemCloseBrackets',
  NumpadAdd: 'Add', NumpadSubtract: 'Subtract', NumpadMultiply: 'Multiply',
  NumpadDivide: 'Divide', NumpadDecimal: 'Decimal', NumpadEnter: 'Enter',
  MediaTrackNext: 'MediaNextTrack', MediaTrackPrevious: 'MediaPreviousTrack',
  AudioVolumeUp: 'VolumeUp', AudioVolumeDown: 'VolumeDown', AudioVolumeMute: 'VolumeMute',
  ' ': 'Space', ArrowLeft: 'Left', ArrowRight: 'Right', ArrowUp: 'Up', ArrowDown: 'Down',
};

type Modifiers = { ctrlKey: boolean; altKey: boolean; shiftKey: boolean; metaKey: boolean };
function chord(key: string, event: Modifiers) {
  return [event.ctrlKey && 'Ctrl', event.altKey && 'Alt', event.shiftKey && 'Shift', event.metaKey && 'Win', key].filter(Boolean).join('+');
}

export function ShortcutField({ value, label, onChange, onCommit, onCapture, allowMouse = false, allowWheel = false }: {
  value: string; label: string; onChange: (value: string) => void; onCommit?: (value: string) => void;
  onCapture?: (active: boolean) => void; allowMouse?: boolean; allowWheel?: boolean;
}) {
  const [recording, setRecording] = useState(false);
  const input = useRef<HTMLInputElement>(null);
  const recordingRef = useRef(false);
  const captureId = useRef<number | null>(null);
  const latest = useRef(value);
  latest.current = value;
  const callbacks = useRef({ onCapture, onChange, onCommit });
  callbacks.current = { onCapture, onChange, onCommit };
  const end = () => {
    recordingRef.current = false;
    setRecording(false);
    const id = captureId.current;
    if (id === null) return;
    captureId.current = null;
    window.chrome?.webview?.postMessage({ command: 'shortcut.capture-end', payload: { id } });
    callbacks.current.onCapture?.(false);
  };
  const begin = () => {
    if (captureId.current !== null) return;
    const id = ++nextCaptureId;
    captureId.current = id;
    window.chrome?.webview?.postMessage({ command: 'shortcut.capture-begin', payload: { id } });
    callbacks.current.onCapture?.(true);
  };
  const change = (next: string) => { latest.current = next; callbacks.current.onChange(next); };
  const finish = (next: string) => {
    change(next);
    end();
    callbacks.current.onCommit?.(next);
  };
  useEffect(() => {
    const bridge = window.chrome?.webview;
    const receive = (event: MessageEvent) => {
      if (event.data?.type !== 'shortcut-recorded' || captureId.current === null || event.data.id !== captureId.current) return;
      const next = String(event.data.shortcut ?? '');
      if (!next) { end(); return; }
      if (recordingRef.current) finish(next);
    };
    bridge?.addEventListener?.('message', receive);
    return () => bridge?.removeEventListener?.('message', receive);
  }, []);
  useEffect(() => () => {
    const id = captureId.current;
    if (id === null) return;
    captureId.current = null;
    window.chrome?.webview?.postMessage({ command: 'shortcut.capture-end', payload: { id } });
    callbacks.current.onCapture?.(false);
  }, []);
  return <div className="input-action-row" onBlur={event => {
    if (event.currentTarget.contains(event.relatedTarget as Node | null)) return;
    const wasRecording = recordingRef.current;
    end();
    if (!wasRecording) callbacks.current.onCommit?.(latest.current.trim());
  }}>
    <input ref={input} className="white-control" aria-label={label} value={recording ? t('shortcut.recording') : value} readOnly={recording}
      onFocus={begin} onChange={event => { begin(); change(event.target.value); }}
      onKeyDown={event => {
        if (!recordingRef.current) {
          if (event.key === 'Enter') { event.preventDefault(); end(); callbacks.current.onCommit?.(latest.current.trim()); }
          return;
        }
        event.preventDefault(); event.stopPropagation();
        if (event.repeat || event.nativeEvent.isComposing || ['Control', 'Alt', 'Shift', 'Meta', 'AltGraph', 'Dead', 'Unidentified', 'Process'].includes(event.key)) return;
        const key = event.code.startsWith('Key') ? event.code.slice(3) : event.code.startsWith('Digit') ? event.code.slice(5) : /^Numpad\d$/.test(event.code) ? 'NumPad' + event.code.slice(6) : keys[event.code] ?? keys[event.key] ?? event.key;
        const next = chord(key, event);
        if (next === 'Escape') { end(); return; }
        finish(next);
      }}
      onMouseDown={event => {
        if (!recordingRef.current || !allowMouse) return;
        const key = ['MouseLeft', 'MouseMiddle', 'MouseRight', 'MouseX1', 'MouseX2'][event.button];
        if (!key) return;
        event.preventDefault();
        finish(chord(key, event));
      }}
      onContextMenu={event => { if (recordingRef.current) event.preventDefault(); }}
      onWheel={event => {
        if (!recordingRef.current || !(allowMouse || allowWheel) || event.deltaY === 0) return;
        event.stopPropagation();
        finish(chord(event.deltaY < 0 ? 'WheelUp' : 'WheelDown', event));
      }} />
    <button type="button" className="secondary-button" onClick={() => {
      if (recordingRef.current) { end(); return; }
      begin(); recordingRef.current = true; setRecording(true); input.current?.focus();
      window.chrome?.webview?.postMessage({ command: 'shortcut.record-begin', payload: { id: captureId.current, allowMouse, allowWheel: allowMouse || allowWheel } });
    }}>{recording ? t('shortcut.cancel') : allowMouse ? t('shortcut.assignKeyMouse') : t('shortcut.assignKey')}</button>
  </div>;
}
