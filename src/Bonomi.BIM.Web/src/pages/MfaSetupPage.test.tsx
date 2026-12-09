import { render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it, vi } from 'vitest';
import { MfaSetupPage, otpauthUri } from './MfaSetupPage';

describe('otpauthUri', () => {
  it('gera o URI padrão para apps autenticadores', () =>
    expect(otpauthUri('admin@bim.local', 'ABCD EFGH')).toBe(
      'otpauth://totp/Bonomi%20BIM:admin%40bim.local?secret=ABCDEFGH&issuer=Bonomi%20BIM&digits=6'));
});

describe('MfaSetupPage', () => {
  it('mostra a chave, ativa com o código e exibe os códigos de recuperação', async () => {
    const getSharedKey = vi.fn().mockResolvedValue('ABCDEFGH');
    const enable = vi.fn().mockResolvedValue({ recoveryCodes: ['aaa-111', 'bbb-222'] });
    const onDone = vi.fn();
    render(<MfaSetupPage email="admin@bim.local" getSharedKey={getSharedKey} enable={enable} onDone={onDone} />);

    expect(await screen.findByText('ABCDEFGH')).toBeInTheDocument();
    await userEvent.type(screen.getByLabelText(/código/i), '123456');
    await userEvent.click(screen.getByRole('button', { name: /ativar/i }));

    expect(enable).toHaveBeenCalledWith('123456');
    expect(await screen.findByText('aaa-111')).toBeInTheDocument();
    await userEvent.click(screen.getByRole('button', { name: /entrar novamente/i }));
    expect(onDone).toHaveBeenCalled();
  });

  it('informa código inválido', async () => {
    render(<MfaSetupPage email="a@b.c" getSharedKey={vi.fn().mockResolvedValue('K')}
      enable={vi.fn().mockRejectedValue(new Error('HTTP 400'))} onDone={vi.fn()} />);
    await screen.findByText('K');
    await userEvent.type(screen.getByLabelText(/código/i), '000000');
    await userEvent.click(screen.getByRole('button', { name: /ativar/i }));
    expect(await screen.findByRole('alert')).toHaveTextContent(/código inválido/i);
  });
});
