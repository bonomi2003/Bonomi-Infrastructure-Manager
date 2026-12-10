import { useEffect, useState } from 'react';
import Alert from '@mui/material/Alert';
import Box from '@mui/material/Box';
import Button from '@mui/material/Button';
import Dialog from '@mui/material/Dialog';
import DialogActions from '@mui/material/DialogActions';
import DialogContent from '@mui/material/DialogContent';
import DialogTitle from '@mui/material/DialogTitle';
import FormControlLabel from '@mui/material/FormControlLabel';
import LinearProgress from '@mui/material/LinearProgress';
import MenuItem from '@mui/material/MenuItem';
import Switch from '@mui/material/Switch';
import TextField from '@mui/material/TextField';
import Typography from '@mui/material/Typography';
import type { BackupPolicy, SaveBackupPolicy } from '../api/types';
import { formatDateTime } from '../lib/databases';

interface Props {
  database: { id: string; name: string };
  load: (databaseId: string) => Promise<BackupPolicy>;
  save: (databaseId: string, body: SaveBackupPolicy) => Promise<BackupPolicy>;
  canEdit: boolean;
  onClose: () => void;
  onSaved?: (policy: BackupPolicy) => void;
}

const days: [string, string][] = [
  ['Sunday', 'Domingo'], ['Monday', 'Segunda'], ['Tuesday', 'Terça'], ['Wednesday', 'Quarta'],
  ['Thursday', 'Quinta'], ['Friday', 'Sexta'], ['Saturday', 'Sábado'],
];

type NumberField = 'logIntervalSeconds' | 'differentialIntervalHours' | 'monthlyDay' | 'fullRetentionDays'
  | 'differentialRetentionDays' | 'logRetentionDays' | 'monthlyRetentionMonths';

/** Política de backup por banco e agenda do teste de restauração (SDD §19.2, §19.3). */
export function BackupPolicyDialog({ database, load, save, canEdit, onClose, onSaved }: Props) {
  const [policy, setPolicy] = useState<BackupPolicy | null>(null);
  const [form, setForm] = useState<SaveBackupPolicy | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [saving, setSaving] = useState(false);

  useEffect(() => {
    let live = true;
    load(database.id)
      .then((p) => {
        if (!live) return;
        setPolicy(p);
        const { databaseId: _id, databaseName: _name, isDefault: _d, updatedAt: _at, updatedBy: _by, ...values } = p;
        setForm(values);
      })
      .catch((e) => live && setError(e instanceof Error ? e.message : String(e)));
    return () => { live = false; };
  }, [database.id, load]);

  const set = <K extends keyof SaveBackupPolicy>(key: K, value: SaveBackupPolicy[K]) => setForm((f) => (f ? { ...f, [key]: value } : f));
  const num = (key: NumberField, label: string, help?: string) => (
    <TextField label={label} type="number" size="small" value={form?.[key] ?? ''} disabled={!canEdit} helperText={help}
      onChange={(e) => set(key, Number(e.target.value))} slotProps={{ htmlInput: { min: 0 } }} />
  );
  const time = (key: 'fullAtUtc' | 'monthlyAtUtc' | 'restoreTestAtUtc', label: string) => (
    <TextField label={label} type="time" size="small" value={form?.[key] ?? ''} disabled={!canEdit}
      onChange={(e) => set(key, e.target.value)} slotProps={{ inputLabel: { shrink: true } }} />
  );

  const submit = async () => {
    if (!form) return;
    setSaving(true);
    setError(null);
    try {
      const saved = await save(database.id, form);
      onSaved?.(saved);
      onClose();
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e));
    } finally {
      setSaving(false);
    }
  };

  const grid = { display: 'grid', gridTemplateColumns: { xs: '1fr', sm: '1fr 1fr' }, gap: 2, mb: 2 } as const;

  return (
    <Dialog open onClose={onClose} maxWidth="md" fullWidth>
      <DialogTitle>{`Política de backup de ${database.name}`}</DialogTitle>
      <DialogContent>
        {!form && !error && <LinearProgress />}
        {error && <Alert severity="error" sx={{ mb: 2 }}>{error}</Alert>}
        {form && (
          <>
            <Typography variant="body2" color="text.secondary" sx={{ mb: 2 }}>
              {policy?.isDefault
                ? 'Política padrão da especificação (seção 6.6). Ao salvar, ela passa a valer só para este banco.'
                : `Alterada por ${policy?.updatedBy ?? '—'} em ${formatDateTime(policy?.updatedAt ?? null)}.`}
              {' '}Horários em UTC. O agente recebe a política pelo canal seguro e continua com a última recebida se o BIM cair.
            </Typography>

            <FormControlLabel sx={{ mb: 1 }} disabled={!canEdit} label="Backup automático pelo BIM"
              control={<Switch checked={!!form.automaticEnabled} onChange={(e) => set('automaticEnabled', e.target.checked)} />} />
            <Typography variant="body2" color="text.secondary" sx={{ mb: 2 }}>
              Desligado, o banco só é monitorado (útil quando outra ferramenta cuida dele). Ligado, o agente faz um completo próprio e
              segue a agenda abaixo.
            </Typography>

            <Typography variant="subtitle2" sx={{ mb: 1 }}>Agenda</Typography>
            <Box sx={grid}>
              <Box sx={{ display: 'flex', gap: 1, alignItems: 'center' }}>
                {time('fullAtUtc', 'Completo diário às (UTC)')}
                <FormControlLabel label="Ligado" disabled={!canEdit}
                  control={<Switch checked={form.fullEnabled} onChange={(e) => set('fullEnabled', e.target.checked)} />} />
              </Box>
              {num('logIntervalSeconds', 'Intervalo do log (s)', '0 desliga; de 15 s a 1 h')}
              {num('differentialIntervalHours', 'Diferencial a cada (h)', '0 desliga')}
              <Box sx={{ display: 'flex', gap: 1 }}>
                {num('monthlyDay', 'Mensal no dia', '0 desliga; COPY_ONLY')}
                {time('monthlyAtUtc', 'Mensal às (UTC)')}
              </Box>
            </Box>

            <Typography variant="subtitle2" sx={{ mb: 1 }}>Retenção</Typography>
            <Box sx={grid}>
              {num('fullRetentionDays', 'Completos (dias)')}
              {num('differentialRetentionDays', 'Diferenciais (dias)')}
              {num('logRetentionDays', 'Logs (dias)', 'não pode passar a dos completos')}
              {num('monthlyRetentionMonths', 'Mensais (meses)')}
            </Box>
            <FormControlLabel sx={{ mb: 2 }} disabled={!canEdit}
              label="Limpeza automática dos backups vencidos"
              control={<Switch checked={form.retentionEnabled} onChange={(e) => set('retentionEnabled', e.target.checked)} />} />
            <Typography variant="caption" color="text.secondary" sx={{ display: 'block', mb: 2 }}>
              O agente nunca apaga o completo mais novo nem um arquivo de que a cadeia ainda precisa.
            </Typography>

            <Typography variant="subtitle2" sx={{ mb: 1 }}>Teste de restauração semanal</Typography>
            <Box sx={grid}>
              <TextField select size="small" label="Dia" value={form.restoreTestDay ?? ''} disabled={!canEdit}
                onChange={(e) => set('restoreTestDay', e.target.value === '' ? null : e.target.value)}>
                <MenuItem value="">Desligado</MenuItem>
                {days.map(([v, l]) => <MenuItem key={v} value={v}>{l}</MenuItem>)}
              </TextField>
              {time('restoreTestAtUtc', 'Teste às (UTC)')}
            </Box>
          </>
        )}
      </DialogContent>
      <DialogActions>
        <Button onClick={onClose}>{canEdit ? 'Cancelar' : 'Fechar'}</Button>
        {canEdit && <Button variant="contained" disabled={!form || saving} onClick={() => void submit()}>Salvar</Button>}
      </DialogActions>
    </Dialog>
  );
}
