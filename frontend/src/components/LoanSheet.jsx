import { useEffect, useRef, useState } from 'react';
import { createPortal } from 'react-dom';
import { api } from '../api/client';
import { printHandoverSheets } from '../utils/printPageSize';
import { LOAI_LABELS, LOAI_LABELS_EN } from '../utils/deviceTypes';
import { useT } from '../i18n';
import { LdapAutocompleteField } from './LdapAutocompleteField';
import { usePrintLabels } from '../context/PrintLabelsContext';
import smcLogo from '../img/Logo_SMC_Corporation.svg';

export function buildLoanData() {
  return {
    borrower_name: '',
    department: '',
    employee_id: '',
    cost_center: '',
    borrowed_at: toInputValue(new Date()),
    due_at: '',
    notes: '',
    devices: [],
    signature: '',
  };
}

const MANUAL_DEVICE_PRESETS = ['Chuột', 'Bàn phím', 'Thiết bị trình chiếu/Máy chiếu', 'Sạc/Adapter', 'Cáp HDMI/VGA', 'Loa/Tai nghe'];

function toInputValue(value) {
  if (!value) return '';
  const d = value instanceof Date ? value : new Date(value);
  if (Number.isNaN(d.getTime())) return '';
  const pad = (n) => String(n).padStart(2, '0');
  return `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}T${pad(d.getHours())}:${pad(d.getMinutes())}`;
}

function toApiValue(inputValue) {
  return inputValue ? `${inputValue}:00` : null;
}

export function formatDateTimeDisplay(value) {
  if (!value) return '';
  const d = new Date(value);
  if (Number.isNaN(d.getTime())) return '';
  const pad = (n) => String(n).padStart(2, '0');
  return `${pad(d.getDate())}/${pad(d.getMonth() + 1)}/${d.getFullYear()} ${pad(d.getHours())}:${pad(d.getMinutes())}`;
}

function SignaturePad({ onChange }) {
  const { t } = useT();
  const canvasRef = useRef(null);
  const drawingRef = useRef(false);
  const lastRef = useRef(null);
  const emptyRef = useRef(true);

  useEffect(() => {
    const canvas = canvasRef.current;
    const ctx = canvas.getContext('2d');
    const ratio = window.devicePixelRatio || 1;
    const rect = canvas.getBoundingClientRect();
    canvas.width = rect.width * ratio;
    canvas.height = rect.height * ratio;
    ctx.scale(ratio, ratio);
    ctx.lineWidth = 2.2;
    ctx.lineCap = 'round';
    ctx.lineJoin = 'round';
    ctx.strokeStyle = '#13223f';
  }, []);

  function pos(event) {
    const rect = canvasRef.current.getBoundingClientRect();
    const point = event.touches ? event.touches[0] : event;
    return { x: point.clientX - rect.left, y: point.clientY - rect.top };
  }
  function draw(point) {
    const ctx = canvasRef.current.getContext('2d');
    ctx.beginPath();
    ctx.moveTo(lastRef.current.x, lastRef.current.y);
    ctx.lineTo(point.x, point.y);
    ctx.stroke();
    lastRef.current = point;
    emptyRef.current = false;
  }
  function finish() {
    drawingRef.current = false;
    window.removeEventListener('mousemove', onWindowMouseMove);
    window.removeEventListener('mouseup', onWindowMouseUp);
    onChange(emptyRef.current ? '' : canvasRef.current.toDataURL('image/png'));
  }
  function onWindowMouseMove(event) { if (drawingRef.current) draw(pos(event)); }
  function onWindowMouseUp() { if (drawingRef.current) finish(); }
  function startMouse(event) {
    event.preventDefault();
    drawingRef.current = true;
    lastRef.current = pos(event);
    window.addEventListener('mousemove', onWindowMouseMove);
    window.addEventListener('mouseup', onWindowMouseUp);
  }
  function startTouch(event) {
    event.preventDefault();
    drawingRef.current = true;
    lastRef.current = pos(event);
  }
  function moveTouch(event) {
    if (!drawingRef.current) return;
    event.preventDefault();
    draw(pos(event));
  }
  function endTouch() {
    if (drawingRef.current) finish();
  }
  function clear() {
    const canvas = canvasRef.current;
    const ctx = canvas.getContext('2d');
    ctx.clearRect(0, 0, canvas.width, canvas.height);
    emptyRef.current = true;
    onChange('');
  }

  return (
    <div className="sig-pad-wrap">
      <canvas
        ref={canvasRef}
        className="sig-pad-canvas"
        onMouseDown={startMouse}
        onTouchStart={startTouch} onTouchMove={moveTouch} onTouchEnd={endTouch}
      />
      <button type="button" className="btn-secondary sig-pad-clear" onClick={clear}>{t('loan.sigClear')}</button>
    </div>
  );
}

const LOAN_ROWS_PER_PAGE = 26;
const LOAN_MIN_ROWS = 20;

export function LoanSheet({ no, data, returnedAt, returnSignature }) {
  const devices = data.devices || [];
  const { label } = usePrintLabels();
  const { t } = useT();
  const pageCount = Math.max(1, Math.ceil(devices.length / LOAN_ROWS_PER_PAGE));
  const pages = Array.from({ length: pageCount }, (_, p) => devices.slice(p * LOAN_ROWS_PER_PAGE, (p + 1) * LOAN_ROWS_PER_PAGE));
  const lastPage = pages[pages.length - 1];
  while (lastPage.length < LOAN_MIN_ROWS) lastPage.push(null);

  return (
    <>
      {pages.map((rows, pageIndex) => {
        const isLast = pageIndex === pageCount - 1;
        return (
          <div className="hv-sheet loan-sheet" key={pageIndex}>
            <div className="loan-sheet-table">
              <div className="loan-sheet-row">
                <div className="loan-sheet-cell">
                  <div className="hv-head">
                    <img src={smcLogo} alt="SMC" />
                    <div className="hv-title">
                      <h1>{label('loan.title_en')}</h1>
                      <p>{label('loan.title_vi')}</p>
                    </div>
                    <div className="hv-formno">{pageCount > 1 ? `page ${pageIndex + 1}/${pageCount}` : <>&nbsp;</>}</div>
                  </div>

                  <div className="hv-reg">
                    <span />
                    <span className="hv-no">No.: <b>{no}</b></span>
                  </div>

                  <table className="hv-info">
                    <colgroup><col style={{ width: '22%' }} /><col style={{ width: '28%' }} /><col style={{ width: '22%' }} /><col style={{ width: '28%' }} /></colgroup>
                    <tbody>
                      <tr>
                        <th>{label('loan.field_full_name_en')} <i className="hv-vi-inline">({label('loan.field_full_name_vi')})</i>:</th>
                        <td className="hv-center">{data.borrower_name}</td>
                        <th>{label('loan.field_department_en')} <i className="hv-vi-inline">({label('loan.field_department_vi')})</i>:</th>
                        <td className="hv-center">{data.department || '—'}</td>
                      </tr>
                      <tr>
                        <th>{label('loan.field_employee_id_en')} <i className="hv-vi-inline">({label('loan.field_employee_id_vi')})</i>:</th>
                        <td className="hv-center">{data.employee_id || '—'}</td>
                        <th>{label('loan.field_cost_center_en')} <i className="hv-vi-inline">({label('loan.field_cost_center_vi')})</i>:</th>
                        <td className="hv-center">{data.cost_center || '—'}</td>
                      </tr>
                    </tbody>
                  </table>

                  <div className="hv-band hv-band-gap">{label('loan.band_devices')}</div>
                  <table className="hv-attach-table">
                    <colgroup>
                      <col style={{ width: '8%' }} /><col style={{ width: '27%' }} /><col style={{ width: '25%' }} />
                      <col style={{ width: '18%' }} /><col style={{ width: '22%' }} />
                    </colgroup>
                    <thead>
                      <tr><th>{label('loan.col_no')}</th><th>{label('loan.col_device_name')}</th><th>{label('loan.col_serial')}</th><th>{label('loan.col_type')}</th><th>{label('loan.col_model')}</th></tr>
                    </thead>
                    <tbody>
                      {rows.map((item, index) => item === null ? (
                        <tr key={`blank-${index}`}>
                          <td className="hv-center">{pageIndex * LOAN_ROWS_PER_PAGE + index + 1}</td>
                          <td>&nbsp;</td><td>&nbsp;</td><td>&nbsp;</td><td>&nbsp;</td>
                        </tr>
                      ) : (
                        <tr key={item.id}>
                          <td className="hv-center">{pageIndex * LOAN_ROWS_PER_PAGE + index + 1}</td>
                          <td className="hv-center">{item.ten || '—'}</td>
                          <td className="hv-center mono">{item.ma || '—'}</td>
                          <td className="hv-center">{LOAI_LABELS_EN[item.loai] || item.loai}</td>
                          <td className="hv-center">{item.model || '—'}</td>
                        </tr>
                      ))}
                    </tbody>
                  </table>

                  {isLast && data.notes && (
                    <>
                      <div className="hv-band hv-band-gap">{label('loan.band_notes')}</div>
                      <table className="hv-info"><tbody><tr><td>{data.notes}</td></tr></tbody></table>
                    </>
                  )}
                </div>
              </div>

              {isLast && (
                <div className="loan-sheet-row loan-sheet-fill">
                  <div className="loan-sheet-cell">&nbsp;</div>
                </div>
              )}

              {isLast && (
                <div className="loan-sheet-row">
                  <div className="loan-sheet-cell">
                    <div className="hv-signs">
                      <table>
                        <colgroup /><thead><tr><th className="hv-sign-title">{label('loan.sign_borrower')}</th></tr></thead>
                        <tbody>
                          <tr className="hv-sign-space">
                            <td className="hv-center loan-return-cell">
                              {data.signature && <img src={data.signature} alt="signature" className="loan-sig-img" />}
                              {data.borrowed_at && <div className="loan-return-date">{formatDateTimeDisplay(data.borrowed_at)}</div>}
                            </td>
                          </tr>
                        </tbody>
                      </table>
                      <table>
                        <thead><tr><th className="hv-sign-title">{label('loan.sign_return_date')}</th></tr></thead>
                        <tbody>
                          <tr className="hv-sign-space">
                            <td className="hv-center loan-return-cell">
                              {returnedAt ? (
                                <>
                                  {returnSignature && <img src={returnSignature} alt="signature" className="loan-sig-img" />}
                                  <div className="loan-return-date">{formatDateTimeDisplay(returnedAt)}</div>
                                </>
                              ) : <div className="loan-return-pending">{t('loan.notReturnedYet')}</div>}
                            </td>
                          </tr>
                        </tbody>
                      </table>
                    </div>
                  </div>
                </div>
              )}
            </div>
          </div>
        );
      })}
    </>
  );
}

function usePickerSearch(load) {
  const [search, setSearch] = useState('');
  const [rows, setRows] = useState(null);
  const [error, setError] = useState('');
  const loadRef = useRef(load);
  loadRef.current = load;

  useEffect(() => {
    let cancelled = false;
    const timer = setTimeout(() => {
      loadRef.current(search)
        .then((result) => { if (!cancelled) { setRows(result); setError(''); } })
        .catch((err) => { if (!cancelled) setError(err.message); });
    }, 250);
    return () => { cancelled = true; clearTimeout(timer); };
  }, [search]);

  return { search, setSearch, rows, error };
}

function LoanDevicePicker({ excludeIds, onPick, onCancel }) {
  const { t } = useT();
  const picker = usePickerSearch((search) => api.get('/devices', { search, page: 1, pageSize: 20 }).then((result) => result.devices));
  const rows = picker.rows ? picker.rows.filter((item) => !excludeIds.has(item.id)) : picker.rows;
  return (
    <div className="hv-picker-backdrop">
      <div className="hv-picker" role="dialog" aria-label={t('loan.pick.title')}>
        <div className="hv-picker-head">
          <b>{t('loan.pick.title')}</b>
          <button type="button" className="btn-close" aria-label={t('common.close')} onClick={onCancel}>×</button>
        </div>
        <p className="hv-picker-help">{t('loan.pick.help')}</p>
        <input className="form-control" autoFocus placeholder={t('loan.pick.placeholder')} value={picker.search} onChange={(event) => picker.setSearch(event.target.value)} />
        <div className="hv-picker-list">
          {picker.error && <div className="hv-error">{picker.error}</div>}
          {!picker.error && rows === null && <div className="hv-picker-empty">{t('common.loading')}</div>}
          {!picker.error && rows && rows.length === 0 && <div className="hv-picker-empty">{t('loan.pick.empty')}</div>}
          {rows && rows.map((item) => (
            <button type="button" className="hv-picker-row" key={item.id} onClick={() => onPick(item)}>
              <span className="hv-picker-no">{item.ma}</span>
              <span className="hv-picker-main">
                <b>{item.model || item.ten || '—'}</b>
                <small>{[LOAI_LABELS[item.loai] && t(`loai.${item.loai}`), item.producer].filter(Boolean).join(' · ') || t('loan.pick.noInfo')}</small>
              </span>
              <span className="hv-picker-who">{item.user_name || item.phong_ban || ''}</span>
            </button>
          ))}
        </div>
      </div>
    </div>
  );
}

export function LoanModal({ saved, onClose }) {
  const { t } = useT();
  const isReturned = saved?.status === 'returned';
  const editableFields = !saved || !isReturned;
  const [allocated, setAllocated] = useState(saved ? { id: saved.id, no: saved.no } : null);
  const [data, setData] = useState(() => (saved ? {
    borrower_name: saved.borrower_name || '',
    department: saved.department || '',
    employee_id: saved.employee_id || '',
    cost_center: saved.cost_center || '',
    borrowed_at: toInputValue(saved.borrowed_at),
    due_at: toInputValue(saved.due_at),
    notes: saved.data?.notes || '',
    devices: saved.data?.devices || [],
    signature: saved.signature || '',
  } : buildLoanData()));
  const [pickerOpen, setPickerOpen] = useState(false);
  const [manualOpen, setManualOpen] = useState(false);
  const [manualName, setManualName] = useState('');
  const [manualNote, setManualNote] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const [notice, setNotice] = useState('');
  const isNew = !allocated;

  function updateField(key, value) {
    setData((current) => ({ ...current, [key]: value }));
  }
  function addDevice(item) {
    setData((current) => ({ ...current, devices: [...(current.devices || []), item] }));
    setNotice(t('loan.deviceAdded', { code: item.ma || item.ten }));
  }
  function removeDevice(id) {
    setData((current) => ({ ...current, devices: (current.devices || []).filter((item) => item.id !== id) }));
  }
  function addManualDevice() {
    const name = manualName.trim();
    if (!name) return;
    addDevice({ id: `manual-${Date.now()}`, ma: manualNote.trim() || null, ten: name, loai: 'other', model: null, manual: true });
    setManualName(''); setManualNote(''); setManualOpen(false);
  }
  function addManualPreset(name) {
    addDevice({ id: `manual-${Date.now()}`, ma: null, ten: name, loai: 'other', model: null, manual: true });
  }
  function handleLdapPick(match) {
    setData((current) => ({
      ...current,
      borrower_name: match.full_name,
      employee_id: match.employee_id || current.employee_id,
      department: current.department || match.department || current.department,
      cost_center: current.cost_center || match.cost_center || current.cost_center,
    }));
    setNotice(t('loan.ldapPicked', { name: match.full_name }));
  }

  async function persist() {
    if (isNew) {
      if (!data.borrower_name.trim()) throw new Error(t('loan.errNoBorrower'));
      if ((data.devices || []).length === 0) throw new Error(t('loan.errNoDevice'));
      if (!data.signature) throw new Error(t('loan.errNoSignature'));
      const result = await api.post('/loans', {
        borrower_name: data.borrower_name,
        department: data.department || null,
        employee_id: data.employee_id || null,
        cost_center: data.cost_center || null,
        borrowed_at: toApiValue(data.borrowed_at),
        due_at: toApiValue(data.due_at),
        signature: data.signature,
        data: { devices: data.devices, notes: data.notes },
      });
      setAllocated({ id: result.id, no: result.no });
      return result.no;
    }
    await api.put(`/loans/${allocated.id}`, {
      borrower_name: data.borrower_name,
      department: data.department || null,
      employee_id: data.employee_id || null,
      cost_center: data.cost_center || null,
      due_at: toApiValue(data.due_at),
      data: { devices: data.devices, notes: data.notes },
    });
    return allocated.no;
  }

  async function handleSave() {
    setError(''); setNotice(''); setBusy(true);
    try {
      const no = await persist();
      setNotice(t('loan.saved', { no }));
    } catch (err) {
      setError(err.message);
    } finally {
      setBusy(false);
    }
  }
  async function handlePrint() {
    setError(''); setNotice(''); setBusy(true);
    try {
      await persist();
      printHandoverSheets();
    } catch (err) {
      setError(err.message);
    } finally {
      setBusy(false);
    }
  }

  const sheetNo = allocated?.no || t('loan.noPending');

  return (
    <>
      <div className="modal-backdrop">
        <div className="modal-card hv-modal">
          <div className="modal-header">
            <h2 className="modal-title">{t('loan.title')}{allocated ? ` — ${allocated.no}` : ''}</h2>
            <button type="button" className="btn-close" aria-label={t('common.close')} onClick={onClose}>×</button>
          </div>
          <div className="hv-modal-body">
            <div className="hv-form">
              <fieldset>
                <legend>{t('loan.group.borrower')}</legend>
                <div className="hv-fields">
                  <label>
                    {t('loan.f.employee_id')}
                    <LdapAutocompleteField
                      value={data.employee_id}
                      disabled={!editableFields}
                      searchPath="/loans/ldap-search"
                      emptyText={t('loan.ldapEmpty')}
                      onChange={(value) => updateField('employee_id', value)}
                      onSelect={handleLdapPick}
                    />
                  </label>
                  <label>
                    {t('loan.f.borrower_name')}
                    <LdapAutocompleteField
                      value={data.borrower_name}
                      disabled={!editableFields}
                      searchPath="/loans/ldap-search"
                      emptyText={t('loan.ldapEmpty')}
                      onChange={(value) => updateField('borrower_name', value)}
                      onSelect={handleLdapPick}
                    />
                  </label>
                  <label>
                    {t('loan.f.department')}
                    <input className="form-control" value={data.department} disabled={!editableFields} onChange={(event) => updateField('department', event.target.value)} />
                  </label>
                  <label>
                    {t('loan.f.cost_center')}
                    <input className="form-control" value={data.cost_center} disabled={!editableFields} onChange={(event) => updateField('cost_center', event.target.value)} />
                  </label>
                  <label>
                    {t('loan.f.borrowed_at')}
                    <input className="form-control" type="datetime-local" value={data.borrowed_at} disabled={!isNew} onChange={(event) => updateField('borrowed_at', event.target.value)} />
                  </label>
                  <label>
                    {t('loan.f.due_at')}
                    <input className="form-control" type="datetime-local" value={data.due_at} disabled={!editableFields} onChange={(event) => updateField('due_at', event.target.value)} />
                  </label>
                </div>
              </fieldset>
              <fieldset>
                <legend>{t('loan.group.devices')}</legend>
                {(data.devices || []).length > 0 && (
                  <ul className="hv-attach-list">
                    {data.devices.map((item) => (
                      <li key={item.id}>
                        <span className="mono">{item.ma || t('loan.manualBadge')}</span>
                        <span>{LOAI_LABELS[item.loai] ? t(`loai.${item.loai}`) : item.loai}{item.model ? ` · ${item.model}` : ''}</span>
                        {editableFields && <button type="button" onClick={() => removeDevice(item.id)} aria-label={t('loan.removeItem', { code: item.ma || item.ten })}>×</button>}
                      </li>
                    ))}
                  </ul>
                )}
                {editableFields && !manualOpen && (
                  <div className="loan-device-add-row">
                    <button type="button" className="btn-secondary" onClick={() => setPickerOpen(true)}>{t('loan.addDevice')}</button>
                    <button type="button" className="btn-secondary" onClick={() => setManualOpen(true)}>{t('loan.addManualDevice')}</button>
                  </div>
                )}
                {editableFields && (
                  <div className="loan-preset-row">
                    {MANUAL_DEVICE_PRESETS.map((name) => (
                      <button type="button" key={name} className="loan-preset-chip" onClick={() => addManualPreset(name)}>+ {name}</button>
                    ))}
                  </div>
                )}
                {editableFields && manualOpen && (
                  <div className="loan-manual-form">
                    <input className="form-control" placeholder={t('loan.manualNamePlaceholder')} value={manualName} onChange={(event) => setManualName(event.target.value)} autoFocus />
                    <input className="form-control" placeholder={t('loan.manualNotePlaceholder')} value={manualNote} onChange={(event) => setManualNote(event.target.value)} />
                    <div className="loan-manual-actions">
                      <button type="button" className="btn-secondary" onClick={() => { setManualOpen(false); setManualName(''); setManualNote(''); }}>{t('common.close')}</button>
                      <button type="button" className="btn-primary" onClick={addManualDevice} disabled={!manualName.trim()}>{t('loan.addManualConfirm')}</button>
                    </div>
                  </div>
                )}
              </fieldset>
              <fieldset>
                <legend>{t('loan.group.notes')}</legend>
                <div className="hv-fields">
                  <label className="hv-other-field">
                    {t('loan.f.notes')}
                    <input className="form-control" value={data.notes} disabled={!editableFields} onChange={(event) => updateField('notes', event.target.value)} />
                  </label>
                </div>
              </fieldset>
              <fieldset>
                <legend>{t('loan.group.signature')}</legend>
                {isNew ? (
                  <SignaturePad onChange={(value) => updateField('signature', value)} />
                ) : data.signature ? (
                  <img src={data.signature} alt="signature" className="loan-sig-img loan-sig-saved" />
                ) : (
                  <p className="hv-attach-help">{t('loan.noSignature')}</p>
                )}
              </fieldset>
            </div>
            <div className="hv-preview">
              <LoanSheet no={sheetNo} data={data} returnedAt={saved?.returned_at} returnSignature={saved?.return_signature} />
            </div>
          </div>
          <div className="modal-actions modal-footer">
            {error ? <span className="hv-error">{error}</span> : notice && <span className="hv-note">{notice}</span>}
            <button type="button" className="btn-secondary" onClick={onClose}>{t('common.close')}</button>
            {editableFields && <button type="button" className="btn-secondary hv-save" onClick={handleSave} disabled={busy}>{busy ? t('hv.saving') : t('common.save')}</button>}
            <button type="button" className="btn-primary" onClick={handlePrint} disabled={busy}>{t('hv.printSlip')}</button>
          </div>
          {pickerOpen && (
            <LoanDevicePicker
              excludeIds={new Set((data.devices || []).map((item) => item.id))}
              onPick={addDevice}
              onCancel={() => setPickerOpen(false)}
            />
          )}
        </div>
      </div>
      {createPortal(
        <div className="handover-print-root">
          <LoanSheet no={sheetNo} data={data} returnedAt={saved?.returned_at} returnSignature={saved?.return_signature} />
        </div>,
        document.body,
      )}
    </>
  );
}

export function ReturnSignatureModal({ item, onClose, onReturned }) {
  const { t } = useT();
  const [signature, setSignature] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');

  async function confirmReturn() {
    if (!signature) { setError(t('loan.errNoReturnSignature')); return; }
    setError(''); setBusy(true);
    try {
      const result = await api.put(`/loans/${item.id}/return`, { signature });
      onReturned(result);
    } catch (err) {
      setError(err.message);
    } finally {
      setBusy(false);
    }
  }

  return (
    <div className="modal-backdrop">
      <div className="modal-card">
        <div className="modal-header">
          <h2 className="modal-title">{t('loan.returnTitle', { no: item.no })}</h2>
          <button type="button" className="btn-close" aria-label={t('common.close')} onClick={onClose}>×</button>
        </div>
        <div className="hv-modal-body">
          <fieldset>
            <legend>{t('loan.group.returnSignature')}</legend>
            <SignaturePad onChange={setSignature} />
          </fieldset>
        </div>
        <div className="modal-actions modal-footer">
          {error && <span className="hv-error">{error}</span>}
          <button type="button" className="btn-secondary" onClick={onClose}>{t('common.close')}</button>
          <button type="button" className="btn-primary" onClick={confirmReturn} disabled={busy}>{busy ? t('hv.saving') : t('common.save')}</button>
        </div>
      </div>
    </div>
  );
}
