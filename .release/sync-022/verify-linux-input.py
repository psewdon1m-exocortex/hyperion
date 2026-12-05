"""Exact CI input verification and bounded native x64 smoke on the publisher VM."""
import hashlib,http.client,io,json,os,pathlib,signal,socket,struct,subprocess,tarfile,time,urllib.error,urllib.request,zipfile
out=pathlib.Path(os.environ['RUNNER_TEMP'])/'sync-022'
r=json.loads((out/'request.json').read_bytes());info=json.loads((out/'linux-ci-inputs.json').read_bytes())
assert r['sourceRevision']==info['source']=='b07364ed3f6f4edd2512e6b89852ec798f8010ed'
assert info['ci']==r['requiredCI']['runId']==47570088938
available=int(next(line.split()[1] for line in pathlib.Path('/proc/meminfo').read_text().splitlines() if line.startswith('MemAvailable:')))*1024
assert available>=9*1024**3,'8GiB RAM reserve plus bounded smoke allowance required'
pin=info['artifact'];assert pin['name']=='neptune-linux-review-'+info['source'] and pin['bytes']<200*1024**2
class NoRedirect(urllib.request.HTTPRedirectHandler):
 def redirect_request(self,*args,**kwargs):return None
client=urllib.request.build_opener(NoRedirect)
url='https://api.github.com/repos/'+r['repository']+'/actions/artifacts/'+str(pin['id'])+'/zip'
q=urllib.request.Request(url,headers={'Accept':'application/vnd.github+json','Authorization':'Bearer '+os.environ['GH_TOKEN']})
try:client.open(q,timeout=30);raise AssertionError('Artifact redirect expected')
except urllib.error.HTTPError as error:
 assert error.code==302;target=error.headers['Location']
assert target.startswith('https:')
with urllib.request.urlopen(target,timeout=60) as stream:data=stream.read(pin['bytes']+1)
assert len(data)==pin['bytes'] and 'sha256:'+hashlib.sha256(data).hexdigest()==pin['digest']
native=out/'linux-native';native.mkdir()
rows=[];env={k:os.environ[k] for k in ['PATH','HOME','LANG','TMPDIR'] if k in os.environ}
env['DOTNET_BUNDLE_EXTRACT_BASE_DIR']=str(native/'bundle-cache')
with zipfile.ZipFile(io.BytesIO(data)) as archive:
 for row in info['rows']:
  runtime=row['runtime'];blob=archive.read('neptune-qualified-'+runtime+'.tar.gz')
  assert hashlib.sha256(blob).hexdigest()==row['input_sha256']
  with tarfile.open(fileobj=io.BytesIO(blob),mode='r:gz') as tar:
   members=[x for x in tar if x.name.removeprefix('./')=='Neptune.Linux']
   assert len(members)==1 and members[0].isfile() and members[0].size<512*1024**2
   binary=tar.extractfile(members[0]).read()
  assert hashlib.sha256(binary).hexdigest()==row['daemon_sha256'] and binary[:4]==b'\x7fELF'
  assert struct.unpack_from('<H',binary,18)[0]=={'linux-x64':62,'linux-arm64':183}[runtime]
  if runtime=='linux-arm64':rows.append({'runtime':runtime,'execution':'NOT_RUN_OWNER_EXTERNAL_ENVIRONMENT_DISPOSITION','daemonSHA256':row['daemon_sha256']});continue
  exe=native/'neptuned';exe.write_bytes(binary);exe.chmod(0o755)
  version=subprocess.run([str(exe),'version'],check=True,capture_output=True,text=True,timeout=30,env=env).stdout.strip()
  assert version==r['version']=='0.2.2'
  state=native/'state';state.mkdir();sock=native/'neptune.sock'
  config={'Neptune':{'StateDirectory':str(state),'RegistryPath':str(state/'projects.json'),'SocketPath':str(sock),'KernelOrigin':'https://127.0.0.1:1','KernelTokenFile':str(native/'absent-token'),'MaxParallelProjects':1,'RegisterRefreshSeconds':60,'RemoteControlPollSeconds':15,'UpdaterSocketPath':str(native/'absent-updater.sock'),'UpdaterAgentTokenFile':str(native/'absent-updater-token')}}
  (native/'appsettings.json').write_text(json.dumps(config))
  log=(native/'stdout.log').open('wb');errorlog=(native/'stderr.log').open('wb')
  actor=subprocess.Popen([str(exe),'--contentRoot',str(native)],cwd=native,env=env,stdout=log,stderr=errorlog)
  (native/'started.json').write_text(json.dumps({'pid':actor.pid,'daemonSHA256':row['daemon_sha256'],'source':info['source'],'scope':'fresh temporary state/Unix socket, no production registrations or credentials'}))
  deadline=time.monotonic()+30
  while not sock.exists():
   assert actor.poll() is None,'Exact native daemon exited before socket readiness'
   assert time.monotonic()<deadline,'Native socket readiness timed out; original actor retained'
   time.sleep(.1)
  stream=socket.socket(socket.AF_UNIX,socket.SOCK_STREAM);stream.settimeout(5);stream.connect(str(sock))
  stream.sendall(b'GET /v1/health HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n')
  response=http.client.HTTPResponse(stream);response.begin();body=json.loads(response.read(65536));stream.close()
  assert response.status==200 and body['status']=='ok' and body['product']=='neptune-linux' and body['version']=='0.2.2'
  actor.send_signal(signal.SIGTERM);code=actor.wait(timeout=30);log.close();errorlog.close()
  assert code==0 and not sock.exists(),'Native daemon did not stop cleanly and remove its owned socket'
  rows.append({'runtime':runtime,'execution':'PASS_NATIVE_VERSION_START_REAL_UNIX_HEALTH_GRACEFUL_STOP','daemonSHA256':row['daemon_sha256'],'version':version,'healthStatus':response.status,'actualExit':code,'socketRemoved':True,'productionDataAccessed':False})
(out/'linux-native-smoke.json').write_text(json.dumps({'status':'PASS_EXACT_CI_X64_NATIVE_SMOKE_ARM64_EXPLICIT_NOT_RUN','source':info['source'],'ci':info['ci'],'rows':rows,'systemdInstalledUpgradeClaimed':False},indent=2)+'\n')
print('Exact x64 release daemon version/start/real Unix HTTP health/graceful stop passed; ARM64 native execution not claimed.')
