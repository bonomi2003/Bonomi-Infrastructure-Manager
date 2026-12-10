import { useCallback, useEffect, useState } from 'react';
import Alert from '@mui/material/Alert';
import Box from '@mui/material/Box';
import Button from '@mui/material/Button';
import Chip from '@mui/material/Chip';
import Paper from '@mui/material/Paper';
import Stack from '@mui/material/Stack';
import Table from '@mui/material/Table';
import TableBody from '@mui/material/TableBody';
import TableCell from '@mui/material/TableCell';
import TableHead from '@mui/material/TableHead';
import TableRow from '@mui/material/TableRow';
import TextField from '@mui/material/TextField';
import Typography from '@mui/material/Typography';
import DownloadIcon from '@mui/icons-material/FileDownloadOutlined';
import type { AuditEntry, AuditFilter, AuditPage as AuditPageDto, AuditVerification } from '../api/types';
import { formatDateTime } from '../lib/databases';

export interface AuditApi {
  listAudit: (filter: AuditFilter) => Promise<AuditPageDto>;
  exportAudit: (filter: AuditFilter) => Promise<Blob>;
  /** Checkpoint assinado (SDD §26, D37). */
  verifyAudit?: () => Promise<AuditVerification>;
  exportCheckpoints?: () => Promise<Blob>;
}

interface Props {
  api: AuditApi;
  saveBlob?: (name: string, blob: Blob) => void;
}

const errorText = (e: unknown) => (e instanceof Error ? e.message : String(e));
const PAGE = 100;

function defaultSaveBlob(name: string, blob: Blob) {
  const url = URL.createObjectURL(blob);
  const a = document.createElement('a');
  a.href = url;
  a.download = name;
  a.click();
  URL.revokeObjectURL(url);
}

/** Datas do filtro (datetime-local, horário local) para ISO. */
const toIso = (local: string) => (local ? new Date(local).toISOString() : undefined);

export function AuditPage({ api, saveBlob = defaultSaveBlob }: Props) {
  const [form, setForm] = useState({ actor: '', action: '', target: '', from: '', to: '' });
  const [applied, setApplied] = useState<AuditFilter>({});
  const [items, setItems] = useState<AuditEntry[] | null>(null);
  const [next, setNext] = useState<number | null>(null);
  const [chainValid, setChainValid] = useState<boolean | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [verification, setVerification] = useState<AuditVerification | null>(null);
  const [verifying, setVerifying] = useState(false);

  const verify = async () => {
    if (!api.verifyAudit) return;
    setVerifying(true);
    try { setVerification(await api.verifyAudit()); } catch (e) { setError(errorText(e)); } finally { setVerifying(false); }
  };

  const downloadCheckpoints = async () => {
    if (!api.exportCheckpoints) return;
    try { saveBlob(`checkpoints-auditoria-${new Date().toISOString().slice(0, 10)}.json`, await api.exportCheckpoints()); }
    catch (e) { setError(errorText(e)); }
  };

  const load = useCallback(async (filter: AuditFilter, append: boolean, before?: number) => {
    try {
      const page = await api.listAudit({ ...filter, before, take: PAGE });
      setItems((cur) => (append && cur ? [...cur, ...page.items] : page.items));
      setNext(page.nextBefore);
      setChainValid(page.chainValid);
      setError(null);
    } catch (e) {
      setError(errorText(e));
    }
  }, [api]);

  useEffect(() => { void load({}, false); }, [load]);

  const apply = () => {
    const f: AuditFilter = { actor: form.actor, action: form.action, target: form.target, from: toIso(form.from), to: toIso(form.to) };
    setApplied(f);
    void load(f, false);
  };

  const exportCsv = async () => {
    try {
      saveBlob(`auditoria-${new Date().toISOString().slice(0, 10)}.csv`, await api.exportAudit(applied));
    } catch (e) {
      setError(errorText(e));
    }
  };

  const field = (key: keyof typeof form, label: string, type = 'text') => (
    <TextField size="small" label={label} type={type} value={form[key]} onChange={(e) => setForm({ ...form, [key]: e.target.value })}
      onKeyDown={(e) => { if (e.key === 'Enter') apply(); }}
      slotProps={type === 'datetime-local' ? { inputLabel: { shrink: true } } : undefined} />
  );

  return (
    <Box>
      <Stack direction="row" sx={{ alignItems: 'flex-start', justifyContent: 'space-between', mb: 2 }}>
        <Box>
          <Typography variant="h5" sx={{ fontWeight: 700 }}>Auditoria</Typography>
          <Typography variant="body1" color="text.secondary">Quem fez o quê, quando e de onde. Registros encadeados por hash.</Typography>
        </Box>
        {chainValid !== null && (
          <Chip variant="outlined" color={chainValid ? 'success' : 'error'} data-testid="chain"
            label={chainValid ? 'Cadeia íntegra' : 'Cadeia violada'} />
        )}
      </Stack>

      {api.verifyAudit && (
        <Paper sx={{ p: 2, mb: 2 }}>
          <Stack direction={{ xs: 'column', md: 'row' }} spacing={1.5} sx={{ alignItems: { md: 'center' } }}>
            <Box sx={{ flexGrow: 1 }}>
              <Typography variant="subtitle2">Integridade com checkpoints assinados</Typography>
              <Typography variant="body2" color="text.secondary">
                De hora em hora o BIM assina o último registro com uma chave guardada fora do banco. Quem reescrever a auditoria direto no banco não consegue refazer essas assinaturas.
              </Typography>
            </Box>
            <Button variant="outlined" disabled={verifying} onClick={() => void verify()}>Verificar integridade</Button>
            {api.exportCheckpoints && <Button startIcon={<DownloadIcon />} onClick={() => void downloadCheckpoints()}>Baixar checkpoints</Button>}
          </Stack>
          {verification && (
            <Alert data-testid="verification" sx={{ mt: 2 }} severity={verification.chainValid && verification.checkpointsValid ? 'success' : 'error'}>
              {verification.chainValid && verification.checkpointsValid
                ? `${verification.entries} registros e ${verification.checkpoints} checkpoints assinados conferidos.`
                : verification.problem ?? 'A verificação encontrou um problema.'}
              {verification.lastCheckpoint && ` Último checkpoint na sequência ${verification.lastCheckpoint.sequence}, ${formatDateTime(verification.lastCheckpoint.createdAt)}.`}
              {` Chave ${verification.keyId}.`}
            </Alert>
          )}
        </Paper>
      )}

      <Paper sx={{ p: 2, mb: 2 }}>
        <Stack direction={{ xs: 'column', md: 'row' }} spacing={1.5} sx={{ alignItems: { md: 'center' } }}>
          {field('actor', 'Usuário')}
          {field('action', 'Ação (prefixo)')}
          {field('target', 'Alvo')}
          {field('from', 'De', 'datetime-local')}
          {field('to', 'Até', 'datetime-local')}
          <Button variant="contained" onClick={apply}>Filtrar</Button>
          <Button startIcon={<DownloadIcon />} onClick={() => void exportCsv()}>Exportar CSV</Button>
        </Stack>
      </Paper>

      {error && <Alert severity="error" sx={{ mb: 2 }}>Não foi possível carregar a auditoria ({error}).</Alert>}

      <Paper sx={{ overflowX: 'auto' }}>
        <Table size="small" aria-label="auditoria">
          <TableHead>
            <TableRow>
              <TableCell>#</TableCell>
              <TableCell>Quando</TableCell>
              <TableCell>Usuário</TableCell>
              <TableCell>Origem</TableCell>
              <TableCell>Ação</TableCell>
              <TableCell>Alvo</TableCell>
              <TableCell>Resultado</TableCell>
              <TableCell>Detalhes</TableCell>
            </TableRow>
          </TableHead>
          <TableBody>
            {items?.map((a) => (
              <TableRow key={a.sequence}>
                <TableCell>{a.sequence}</TableCell>
                <TableCell sx={{ whiteSpace: 'nowrap' }}>{formatDateTime(a.at)}</TableCell>
                <TableCell>{a.actor}</TableCell>
                <TableCell>{a.origin}</TableCell>
                <TableCell sx={{ fontFamily: 'monospace', fontSize: 12 }}>{a.action}</TableCell>
                <TableCell sx={{ fontFamily: 'monospace', fontSize: 12, wordBreak: 'break-all' }}>{a.target}</TableCell>
                <TableCell>
                  <Chip size="small" variant="outlined" color={a.result === 'Success' ? 'success' : 'error'} label={a.result === 'Success' ? 'Sucesso' : a.result} />
                </TableCell>
                <TableCell sx={{ maxWidth: 360, wordBreak: 'break-word' }}>{a.details ?? ''}</TableCell>
              </TableRow>
            ))}
          </TableBody>
        </Table>
        {items?.length === 0 && <Typography variant="body2" color="text.secondary" sx={{ p: 3 }}>Nenhum registro para este filtro.</Typography>}
        {next !== null && (
          <Box sx={{ p: 2, textAlign: 'center' }}>
            <Button onClick={() => void load(applied, true, next)}>Carregar mais</Button>
          </Box>
        )}
      </Paper>
    </Box>
  );
}
