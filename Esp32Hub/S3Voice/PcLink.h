#pragma once
#include <atomic>
#include <lwip/sockets.h>
#include <lwip/tcp.h>
#include "VoiceProtocol.h"
#include "LinkPolicy.h"

// The worker owns connecting and closing sockets. A connected descriptor
// only changes owners through a queue. No access to UI, I2C or audio here.
namespace pcLink {
struct Request { char host[16]{}; uint16_t port=0; int retire=-1; };
static QueueHandle_t requests=nullptr,results=nullptr;
static std::atomic<bool> cancelled{false};
static bool pending=false;
static Retry retry;
static uint32_t connectedAt=0;

inline bool openSocket(int fd,const Request& req){
  sockaddr_in addr{};
  addr.sin_family=AF_INET;
  addr.sin_port=htons(req.port);
  if(inet_pton(AF_INET,req.host,&addr.sin_addr)!=1 || fcntl(fd,F_SETFL,O_NONBLOCK)<0) return false;
  if(connect(fd,reinterpret_cast<sockaddr*>(&addr),sizeof(addr))!=0 && errno!=EINPROGRESS) return false;
  uint32_t since=millis();
  for(;;){
    if(cancelled || millis()-since>=1200) return false;
    fd_set writable;
    FD_ZERO(&writable);
    FD_SET(fd,&writable);
    timeval interval{0,50000};
    int n=select(fd+1,nullptr,&writable,nullptr,&interval);
    if(n<0) return false;
    if(n) break;
  }
  int error=0;
  socklen_t len=sizeof(error);
  if(getsockopt(fd,SOL_SOCKET,SO_ERROR,&error,&len)!=0 || error) return false;
  int on=1, idle=5, interval=1, attempts=3;
  setsockopt(fd,IPPROTO_TCP,TCP_NODELAY,&on,sizeof(on));
  setsockopt(fd,SOL_SOCKET,SO_KEEPALIVE,&on,sizeof(on));
  setsockopt(fd,IPPROTO_TCP,TCP_KEEPIDLE,&idle,sizeof(idle));
  setsockopt(fd,IPPROTO_TCP,TCP_KEEPINTVL,&interval,sizeof(interval));
  setsockopt(fd,IPPROTO_TCP,TCP_KEEPCNT,&attempts,sizeof(attempts));
  voice::Greeting greeting;
  since=millis();
  while(!greeting.accepted()){
    if(cancelled || millis()-since>=1800) return false;
    uint8_t b;
    int n=recv(fd,&b,1,MSG_DONTWAIT);
    if(n<0 && (errno==EWOULDBLOCK || errno==EAGAIN || errno==EINTR)){vTaskDelay(pdMS_TO_TICKS(8));continue;}
    if(n!=1 || !greeting.feed(b)) return false;
  }
  return true;
}
inline void worker(void*){
  Request request;
  for(;;){
    if(xQueueReceive(requests,&request,portMAX_DELAY)!=pdTRUE) continue;
    if(request.retire>=0){lwip_close(request.retire);continue;}
    int fd=cancelled?-1:socket(AF_INET,SOCK_STREAM,IPPROTO_TCP);
    if(fd>=0 && (!openSocket(fd,request) || cancelled)){lwip_close(fd);fd=-1;}
    xQueueSend(results,&fd,portMAX_DELAY);
  }
}
inline void begin(){
  requests=xQueueCreate(2,sizeof(Request));
  results=xQueueCreate(1,sizeof(int));
  if(!requests || !results || xTaskCreatePinnedToCore(worker,"desktop-link",5120,nullptr,1,nullptr,0)!=pdPASS){
    if(requests) vQueueDelete(requests);
    if(results) vQueueDelete(results);
    requests=results=nullptr;
    Serial.println("Desktop link unavailable");
  }
}
inline void retire(int fd){
  if(fd<0) return;
  Request r;
  r.retire=fd;
  // At most one outstanding attempt and one retirement.
  // A retired fd came from poll(), so its request has already left the queue.
  auto queued=xQueueSend(requests,&r,0);
  configASSERT(queued==pdTRUE);
}
inline void pause(){
  if(!pending) return;
  cancelled=true;
  int fd;
  if(xQueueReceive(results,&fd,0)==pdTRUE){
    pending=false;
    retire(fd);
  }
}
inline int poll(const char* host,uint16_t port){
  if(!requests) return -1;
  if(pending){
    int fd;
    if(xQueueReceive(results,&fd,0)!=pdTRUE) return -1;
    pending=false;
    if(cancelled){retire(fd);return -1;}
    if(fd<0) retry.failed(millis());
    return fd;
  }
  if(!retry.due(millis())) return -1;
  Request request;
  snprintf(request.host,sizeof(request.host),"%s",host);
  request.port=port;
  cancelled=false;
  pending=xQueueSend(requests,&request,0)==pdTRUE;
  return -1;
}
}
